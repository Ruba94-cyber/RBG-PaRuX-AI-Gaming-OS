using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;
using PaRuX.Server.Knowledge;
using System.Text.Json;
using PaRuX.Contracts;

namespace PaRuX.Server;

public static class RoleOverrideOrigin
{
    /// <summary>Chosen by the user or an explicit persist-this-load request.</summary>
    public const string User = "user";
    public const string AutoAssigned = "auto-assigned";
    /// <summary>The origin cannot be verified because its sidecar is absent or does not match the override.</summary>
    public const string UnknownLegacy = "unknown-legacy";
    public const string UnknownLegacyReason = "PaRuX cannot tell whether this choice was yours, so it keeps the choice until you confirm or release it.";
}

/// <summary>
/// Resolves where the local AI runtime (llama.cpp builds, ComfyUI, GGUF models, ComfyUI
/// checkpoints) lives on disk. Configurable via Settings rather than hardcoded, so a fresh
/// clone of the public repo on a different machine/username isn't broken - the only thing
/// that previously made this portable was luck (MyDocuments resolves per-user, but the actual
/// PowerShell scripts this replaces had the path baked in as a literal string).
///
/// Default: auto-detects an existing "LocalAI" folder next to Documents (this machine's real,
/// already-populated installation - multi-GB of downloaded runtimes/models nobody should have
/// to redownload) before falling back to a fresh %LOCALAPPDATA%\PaRuX\LocalAI for a genuinely
/// new install. Either way, the directory layout underneath (runtime\, models\, config\, logs\)
/// is unchanged, so this is a drop-in replacement, not a new convention.
/// </summary>
public static class LocalAiPaths
{
    /// <summary>
    /// The on-disk name of a native tool, for the platform Core is running on.
    ///
    /// PaRuX hardcoded ".exe" in 30-odd places because it only ever ran on Windows. That is one of
    /// the concrete things stopping a headless Core elsewhere: the same llama.cpp build ships as
    /// "llama-server" on Linux and macOS, and a hardcoded ".exe" makes an installed runtime look
    /// absent. Windows keeps exactly the name it had, so nothing about an existing install changes.
    /// </summary>
    public static string NativeExecutable(string baseName) =>
        OperatingSystem.IsWindows() ? baseName + ".exe" : baseName;

    /// <summary>The text inference server binary: LlamaServerExecutable on Windows, "llama-server"
    /// elsewhere.</summary>
    public static string LlamaServerExecutable { get; } = NativeExecutable("llama-server");

    /// <summary>llama.cpp's benchmark binary, named the same way.</summary>
    public static string LlamaBenchExecutable { get; } = NativeExecutable("llama-bench");

    private static string ConfigPath => Path.Combine(
        PaRuX.Contracts.PaRuXDataRoot.Path, "localai-paths.json");

    internal sealed record InitializedRoot(string Path);
    private static InitializedRoot? _cachedRoot;

    // Optional inspection must not fall through to ResolveRoot or a process-wide test override.
    internal static InitializedRoot? ReadInitializedRoot() =>
        ScopedRoot.Value is null && _testRootFallback is null ? Volatile.Read(ref _cachedRoot) : null;

    /// <summary>
    /// A root that applies only to the logical call context that established it.
    ///
    /// The process-wide cache below is deliberate for the product: one machine has one local AI
    /// installation and re-resolving it per access would re-read config on every path lookup. It is
    /// also what made this class untestable in isolation - a test that needs its own installation
    /// had no way to get one without swapping the shared static, which every other concurrently
    /// running test then saw too.
    ///
    /// An <see cref="AsyncLocal{T}"/> is the correct shape for that: it flows into the async work
    /// started inside the scope (the in-process host, its hosted services, the requests driven
    /// through it) and is invisible everywhere else, so one suite can drive a complete isolated
    /// installation while the rest of the run keeps resolving the real one. It is null in the
    /// product, where nothing ever opens a scope, so the shipped behaviour is byte-identical.
    /// </summary>
    private static readonly AsyncLocal<string?> ScopedRoot = new();
    private static volatile string? _testRootFallback;

    public static string Root
    {
        get
        {
            string? scoped = ScopedRoot.Value ?? _testRootFallback;
            if (scoped != null) return scoped;
            if (Volatile.Read(ref _cachedRoot) is { } cached) return cached.Path;
            var resolved = new InitializedRoot(ResolveRoot());
            return (Interlocked.CompareExchange(ref _cachedRoot, resolved, null) ?? resolved).Path;
        }
    }

    /// <summary>Test seam: resolves <see cref="Root"/> to <paramref name="path"/> for the current
    /// call context until the returned scope is disposed. Nested scopes restore the enclosing
    /// value rather than clearing it.</summary>
    internal static IDisposable UseRootForTests(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("A scoped root is required.", nameof(path));
        Directory.CreateDirectory(path);
        return new RootScope(path);
    }

    private sealed class RootScope : IDisposable
    {
        private readonly string? _previous;
        private readonly string? _previousFallback;
        private bool _disposed;

        internal RootScope(string path)
        {
            _previous = ScopedRoot.Value;
            _previousFallback = _testRootFallback;
            ScopedRoot.Value = path;
            _testRootFallback = path;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            ScopedRoot.Value = _previous;
            _testRootFallback = _previousFallback;
        }
    }

    /// <summary>Persists a new root path (validated to exist) and clears the cache so the next
    /// access picks it up. Used by the Settings UI.</summary>
    public static void SetRoot(string path)
    {
        // A Portable cannot be portable if Settings silently reconnects it to
        // D:\\Models or an old Documents\LocalAI directory. The only accepted
        // selection in ZIP editions is the owned LocalAI folder itself.
        string? portableData = PaRuXDataRoot.FindPortableDataRoot(AppContext.BaseDirectory);
        if (portableData != null)
        {
            string owned = Path.GetFullPath(Path.Combine(portableData, "LocalAI"));
            if (string.IsNullOrWhiteSpace(path) ||
                !string.Equals(Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar),
                    owned.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException(
                    "Portable AI runtime storage must remain under PaRuXData\\LocalAI. " +
                    "Use the MSI edition to manage external runtime folders.");
            Directory.CreateDirectory(owned);
            Volatile.Write(ref _cachedRoot, new InitializedRoot(owned));
            return;
        }
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
            throw new InvalidDataException("The local AI root folder must be an existing directory.");
        Directory.CreateDirectory(Path.GetDirectoryName(ConfigPath)!);
        File.WriteAllText(ConfigPath, JsonSerializer.Serialize(new PathsConfig { Root = path }));
        Volatile.Write(ref _cachedRoot, new InitializedRoot(path));
    }

    // ---- Runtime build install/update/rollback (2026-08-27) ----
    // Every build this project has ever shipped or installed keeps its own uniquely-tagged
    // folder (this exact naming convention already existed for the one build this machine had
    // pre-installed - "llama.cpp-b10549-cuda12.4"/"llama.cpp-b10549-vulkan" - RuntimeInstallService
    // just generalizes the hardcoded tag into a persisted, switchable one). Nothing is ever
    // deleted on install, so "rollback" is only ever repointing this small JSON pointer back to a
    // tag whose folder is still on disk - no separate "keep a backup" step is needed.
    public const string DefaultCudaBuildTag = "b10549";
    public const string DefaultVulkanBuildTag = "b10549";
    private const string CudaFolderSuffix = "cuda12.4";
    private const string VulkanFolderSuffix = "vulkan";
    public static readonly string[] KnownRuntimeBackends = { "text-cuda", "text-vulkan" };

    public static string RuntimeRoot => Path.Combine(Root, "runtime");

    /// <summary>
    /// Corporate Lite ships a CPU-only llama.cpp in "llama.cpp-{tag}-cpu". Returns the newest such folder that holds llama-server, or
    /// null. Nothing else in the Core resolves CPU builds: the CUDA/Vulkan resolvers only know their own folder names.
    /// </summary>
    public static string? FindBundledCpuRuntime(string? runtimeRoot = null) =>
        runtimeRoot is null && CorporateMode.IsActive
            ? ObserveBundledCorporateCpuRuntime().Directory
            : BundledCpuRuntimeSelection.FindDirectory(runtimeRoot ?? RuntimeRoot, LlamaServerExecutable);

    internal static CorporateCpuBundleObservation ObserveBundledCorporateCpuRuntime() =>
        BundledCpuRuntimeSelection.ObserveCorporate(
            Path.Combine(PaRuXDataRoot.Path, "LocalAI", "runtime"), LlamaServerExecutable);

    /// <summary>The Corporate fallback text model, pinned by the package manifest.
    /// Importing another GGUF must never silently change the active fallback just because
    /// its filename sorts earlier. The explicit user-owned Chat role still takes precedence.</summary>
    public static string? FindBundledCorporateModel(string? modelsDirectory = null) =>
        CorporateOfflineReadiness.FindChatModelCandidate(modelsDirectory ?? ModelDownloadService.ModelsDirectory).Candidate;

    /// <summary>The Standard Portable's explicitly pinned starter model. Never
    /// switch to an arbitrary imported GGUF when this file is missing/corrupt:
    /// imported models require an explicit Chat role choice.</summary>
    public static string? FindBundledPortableModel(string? modelsDirectory = null)
    {
        string dir = modelsDirectory ?? ModelDownloadService.ModelsDirectory;
        try
        {
            string marker = Path.Combine(dir, ".portable-default-model");
            if (!File.Exists(marker) || new FileInfo(marker).Length > 4096) return null;
            string name = File.ReadAllText(marker).Trim().Trim('\uFEFF');
            if (!PaRuXPathSafety.IsSimpleFileName(name) ||
                !name.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("mmproj", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("projector", StringComparison.OrdinalIgnoreCase))
                return null;
            string starter = Path.Combine(dir, name);
            return File.Exists(starter) && CorporateModelImportPolicy.IsAcceptableModel(
                name, new FileInfo(starter).Length) &&
                CorporateModelImportPolicy.HasGgufHeader(starter) ? starter : null;
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
        catch (ArgumentException) { return null; }
    }

    /// <summary>Authoritative "Standard Portable starter is included" decision, shared with the UI through
    /// FirstModelAdvice. Null unless this is a non-Corporate portable layout whose pinned starter passes
    /// <see cref="FindBundledPortableModel"/>.</summary>
    public static string? GetBundledPortableStarterFileName(bool corporate, bool portableLayout, string? modelsDirectory = null)
    {
        if (corporate || !portableLayout) return null;
        string? path = FindBundledPortableModel(modelsDirectory);
        return path == null ? null : Path.GetFileName(path);
    }

    internal static bool? ObserveBundledPortableStarterCpuExecutable(RuntimeManagerStatus? status)
    {
        if (status?.Backends is not { } backends) return null;
        var cpu = backends.Where(b => b?.Backend == "text-cpu").Take(2).ToArray();
        return cpu.Length == 1 ? cpu[0].Installed : null;
    }

    public static string RuntimeCudaPath
    {
        get
        {
            string? active = GetActiveRuntimeBuildTag("text-cuda");
            string tag = active ?? DefaultCudaBuildTag;
            string path = Path.Combine(RuntimeRoot, RuntimeFolderName("text-cuda", tag, ResolveCudaToolkit(tag)));
            // No CUDA tag was ever written (for example a root that only recorded text-vulkan) and the built-in default
            // build is not present: an installed CUDA runtime of another tag must still win over Vulkan on NVIDIA.
            if (active == null && !File.Exists(Path.Combine(path, LlamaServerExecutable)))
                return NewestInstalledCudaFolder() ?? path;
            return path;
        }
    }

    /// <summary>The tag the CUDA backend actually resolves to: the configured one, else the folder RuntimeCudaPath picked.</summary>
    public static string EffectiveCudaBuildTag()
    {
        string? active = GetActiveRuntimeBuildTag("text-cuda");
        if (active != null) return active;
        return TryParseRuntimeFolder("text-cuda", Path.GetFileName(RuntimeCudaPath), out string? tag, out _) && tag != null
            ? tag : DefaultCudaBuildTag;
    }

    private static string? NewestInstalledCudaFolder()
    {
        if (!Directory.Exists(RuntimeRoot)) return null;
        string? best = null;
        long bestNumber = -1;
        foreach (string dir in Directory.EnumerateDirectories(RuntimeRoot))
        {
            if (!TryParseRuntimeFolder("text-cuda", Path.GetFileName(dir), out string? tag, out _) || tag == null) continue;
            if (!File.Exists(Path.Combine(dir, LlamaServerExecutable))) continue;
            long number = long.TryParse(tag.TrimStart('b', 'B'), System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out long n) ? n : 0;
            if (number > bestNumber) { bestNumber = number; best = dir; }
        }
        return best;
    }
    public static string RuntimeVulkanPath => Path.Combine(RuntimeRoot, RuntimeFolderName("text-vulkan", GetActiveRuntimeBuildTag("text-vulkan") ?? DefaultVulkanBuildTag));

    /// <summary>The runtime folder a GPU text launch should use. CUDA when it is installed; otherwise the
    /// installed Vulkan runtime, so a machine with an NVIDIA card but only the baseline Vulkan runtime
    /// still starts (and Runtime Manager keeps suggesting CUDA). When neither exists the CUDA folder is
    /// returned so the "not found" message names the runtime PaRuX would install.</summary>
    public static string ResolveGpuTextRuntimePath(bool preferCuda)
    {
        if (!preferCuda) return RuntimeVulkanPath;
        string cuda = RuntimeCudaPath;
        if (File.Exists(Path.Combine(cuda, LlamaServerExecutable))) return cuda;
        string vulkan = RuntimeVulkanPath;
        return File.Exists(Path.Combine(vulkan, LlamaServerExecutable)) ? vulkan : cuda;
    }

    /// <summary>Throws InvalidDataException for anything outside KnownRuntimeBackends - the one
    /// validation gate every runtime-build method below routes through, so an unknown backend
    /// name always fails the same honest way instead of silently resolving to a wrong folder.</summary>
    public static string RuntimeFolderSuffix(string backend) => backend switch
    {
        "text-cuda" => CudaFolderSuffix,
        "text-vulkan" => VulkanFolderSuffix,
        _ => throw new InvalidDataException("Unknown runtime backend \"" + backend + "\". Known backends: " + string.Join(", ", KnownRuntimeBackends) + ".")
    };

    public static string DefaultRuntimeBuildTag(string backend) => backend switch
    {
        "text-cuda" => DefaultCudaBuildTag,
        "text-vulkan" => DefaultVulkanBuildTag,
        _ => throw new InvalidDataException("Unknown runtime backend \"" + backend + "\". Known backends: " + string.Join(", ", KnownRuntimeBackends) + ".")
    };

    /// <summary>CUDA toolkit of builds that predate toolkit-aware folder names ("...-cuda12.4").</summary>
    public const string DefaultCudaToolkit = "12.4";
    private const string CudaToolkitConfigKey = "text-cuda.toolkit";
    /// <summary>Sidecar PaRuX installs write next to llama-server; records the asset facts the folder name encodes.</summary>
    public const string RuntimeSidecarFileName = "parux-runtime.json";

    /// <summary>"13.4" from "llama-b11871-bin-win-cuda-13.4-x64.zip", "12.4" from "...cuda12.4..."; null when the
    /// name carries no CUDA toolkit version (Vulkan or CPU assets).</summary>
    public static string? ParseCudaToolkit(string? assetOrFolderName)
    {
        if (string.IsNullOrWhiteSpace(assetOrFolderName)) return null;
        System.Text.RegularExpressions.Match m = System.Text.RegularExpressions.Regex.Match(
            assetOrFolderName, @"cuda[-_]?(?:cu)?(\d{1,2})\.(\d{1,2})(?!\d)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        return m.Success ? m.Groups[1].Value + "." + m.Groups[2].Value : null;
    }

    public static string RuntimeFolderName(string backend, string tag) => RuntimeFolderName(backend, tag, null);

    /// <summary>Folder for a build. For CUDA the suffix carries the real toolkit ("cuda13.4"); null keeps the
    /// legacy "cuda12.4" so existing folders and callers are unaffected.</summary>
    public static string RuntimeFolderName(string backend, string tag, string? cudaToolkit) =>
        "llama.cpp-" + tag + "-" + (backend == "text-cuda" && !string.IsNullOrWhiteSpace(cudaToolkit)
            ? "cuda" + cudaToolkit
            : RuntimeFolderSuffix(backend));

    /// <summary>CUDA toolkits of the installed folders for a tag (any llama.cpp-{tag}-cuda{N.M} folder holding llama-server).</summary>
    public static List<string> ListInstalledCudaToolkits(string tag)
    {
        var found = new List<string>();
        if (!Directory.Exists(RuntimeRoot)) return found;
        foreach (string dir in Directory.EnumerateDirectories(RuntimeRoot))
        {
            if (!TryParseRuntimeFolder("text-cuda", Path.GetFileName(dir), out string? t, out string? toolkit)
                || t != tag || toolkit == null) continue;
            if (File.Exists(Path.Combine(dir, LlamaServerExecutable))) found.Add(toolkit);
        }
        return found;
    }

    /// <summary>Toolkit the CUDA tag runs on: the persisted choice when that folder is installed, otherwise the
    /// legacy 12.4 folder, otherwise any installed one, otherwise the persisted/legacy value.</summary>
    public static string ResolveCudaToolkit(string tag)
    {
        string? persisted = GetActiveCudaToolkit();
        List<string> installed = ListInstalledCudaToolkits(tag);
        if (persisted != null && installed.Contains(persisted)) return persisted;
        if (installed.Contains(DefaultCudaToolkit)) return DefaultCudaToolkit;
        if (installed.Count > 0) return installed[0];
        return persisted ?? DefaultCudaToolkit;
    }

    /// <summary>Records which toolkit folder a tag should resolve to before the tag itself is activated.</summary>
    internal static void SetCudaToolkitHint(string toolkit) =>
        MutateOverrides(RuntimeBuildConfigPath, working => { working[CudaToolkitConfigKey] = toolkit; return true; });

    /// <summary>The CUDA toolkit persisted for text-cuda (null when nothing was ever persisted).</summary>
    public static string? GetActiveCudaToolkit() =>
        LoadOverrides(RuntimeBuildConfigPath).TryGetValue(CudaToolkitConfigKey, out string? v) && !string.IsNullOrWhiteSpace(v) ? v : null;

    /// <summary>Splits a runtime folder name into build tag and (CUDA only) toolkit; false when it is not this backend's.</summary>
    public static bool TryParseRuntimeFolder(string backend, string folderName, out string? tag, out string? cudaToolkit)
    {
        tag = null; cudaToolkit = null;
        const string prefix = "llama.cpp-";
        if (!folderName.StartsWith(prefix, StringComparison.Ordinal)) return false;
        if (backend == "text-cuda")
        {
            System.Text.RegularExpressions.Match m = System.Text.RegularExpressions.Regex.Match(
                folderName, @"^llama\.cpp-(.+)-cuda(\d{1,2}\.\d{1,2})$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);
            if (!m.Success || string.IsNullOrWhiteSpace(m.Groups[1].Value)) return false;
            tag = m.Groups[1].Value; cudaToolkit = m.Groups[2].Value;
            return true;
        }
        string expectedSuffix = "-" + RuntimeFolderSuffix(backend);
        if (!folderName.EndsWith(expectedSuffix, StringComparison.Ordinal)) return false;
        string t = folderName.Substring(prefix.Length, folderName.Length - prefix.Length - expectedSuffix.Length);
        if (string.IsNullOrWhiteSpace(t)) return false;
        tag = t;
        return true;
    }

    /// <summary>Inverse of RuntimeFolderName - null if the folder name doesn't match this
    /// backend's naming convention (e.g. it belongs to the other backend, or isn't a runtime
    /// build folder at all). CUDA folders of any toolkit version match.</summary>
    public static string? TryParseRuntimeBuildTag(string backend, string folderName) =>
        TryParseRuntimeFolder(backend, folderName, out string? tag, out _) ? tag : null;

    private static string RuntimeBuildConfigPath => Path.Combine(ConfigDir, "runtime-build-config.json");

    /// <summary>Null when this backend has never had an install/rollback performed against it -
    /// callers should treat null as DefaultRuntimeBuildTag(backend), matching this machine's
    /// pre-2026-08-27 hardcoded behavior exactly.</summary>
    public static string? GetActiveRuntimeBuildTag(string backend)
    {
        RuntimeFolderSuffix(backend); // validates
        return LoadOverrides(RuntimeBuildConfigPath).TryGetValue(backend, out string? tag) && !string.IsNullOrWhiteSpace(tag) ? tag : null;
    }

    /// <summary>Only ever repoints to a tag that is verifiably already installed (a real
    /// llama-server.exe present under that tag's folder) - this is what makes both a fresh
    /// install's final step and a rollback safe: it can never leave the pointer aimed at a build
    /// that isn't actually there.</summary>
    public static void SetActiveRuntimeBuildTag(string backend, string tag, string? cudaToolkit = null)
    {
        RuntimeFolderSuffix(backend); // validates
        if (string.IsNullOrWhiteSpace(tag)) throw new InvalidDataException("tag is required.");
        string? toolkit = backend == "text-cuda" ? cudaToolkit ?? ResolveCudaToolkit(tag) : null;
        string folder = Path.Combine(RuntimeRoot, RuntimeFolderName(backend, tag, toolkit));
        if (!File.Exists(Path.Combine(folder, LlamaServerExecutable)))
            throw new InvalidDataException("No installed build \"" + tag + "\" for \"" + backend + "\" was found at " + folder + ".");
        MutateOverrides(RuntimeBuildConfigPath, working =>
        {
            working[backend] = tag;
            if (toolkit != null) working[CudaToolkitConfigKey] = toolkit;
            return true;
        });
    }

    /// <summary>Resets a backend back to DefaultRuntimeBuildTag (this machine's originally
    /// hardcoded build) without requiring that tag's folder to still exist under the new
    /// per-tag-folder scheme - the default build predates this file having ever tracked tags at
    /// all, so it is exempt from SetActiveRuntimeBuildTag's usual "must already be installed"
    /// check. Also the mechanism hermetic tests use to undo a test-only install/rollback against
    /// this machine's real shared config file.</summary>
    public static void ClearActiveRuntimeBuildTag(string backend)
    {
        RuntimeFolderSuffix(backend); // validates
        MutateOverrides(RuntimeBuildConfigPath, working =>
        {
            bool removed = working.Remove(backend);
            if (backend == "text-cuda") removed |= working.Remove(CudaToolkitConfigKey);
            return removed;
        });
    }

    /// <summary>Every locally installed build for a backend - any runtime\ subfolder matching its
    /// naming convention that actually contains llama-server.exe (a partially-extracted or
    /// manually-deleted-binary folder is not "installed").</summary>
    public static List<string> ListInstalledRuntimeBuildTags(string backend)
    {
        RuntimeFolderSuffix(backend); // validates
        if (!Directory.Exists(RuntimeRoot)) return new List<string>();
        var tags = new List<string>();
        foreach (string dir in Directory.EnumerateDirectories(RuntimeRoot))
        {
            string? tag = TryParseRuntimeBuildTag(backend, Path.GetFileName(dir));
            if (tag != null && File.Exists(Path.Combine(dir, LlamaServerExecutable)) && !tags.Contains(tag))
                tags.Add(tag);
        }
        return tags;
    }

    private static string ComfyRootUnder(string root) => Path.Combine(root, "runtime", "ComfyUI_windows_portable");
    internal static string ComfyAppUnder(string root) => Path.Combine(ComfyRootUnder(root), "ComfyUI");
    public static string ComfyRoot => ComfyRootUnder(Root);
    public static string ComfyApp => ComfyAppUnder(Root);
    public static string ComfyPython => Path.Combine(ComfyRoot, "python_embeded", "python.exe");
    public static string ComfyMain => Path.Combine(ComfyApp, "main.py");
    public static string ComfyOutputRoot => Path.Combine(ComfyApp, "output");
    public static string ModelsPath => Path.Combine(Root, "models");
    internal static string ConfigDirUnder(string root) => Path.Combine(root, "config");
    public static string ConfigDir => ConfigDirUnder(Root);
    public static string LogsPath => Path.Combine(Root, "logs");
    // These must remain properties rather than static readonly paths: tests scope Root per logical
    // call context, and capturing ModelsPath during type initialization can pin a later isolated
    // runtime start to the developer's real LocalAI model directory.
    // The shipped profile files. StandardModel below may resolve to a smaller installed fallback instead, so a label that
    // names the profile's flagship must compare against these, never against the resolved property.
    internal static string DefaultStandardModel => DefaultBundledModelPath("standard");
    internal static string DefaultUncensoredModel => DefaultBundledModelPath("uncensored");

    private static string DefaultBundledModelPath(string role)
    {
        VisionProjectorManifest.BundledRoleModel pair = VisionProjectorManifest.Default.BundledPairForRole(role)
            ?? throw new InvalidOperationException("No bundled vision model is configured for the " + role + " role.");
        return Path.Combine(ModelsPath, pair.ModelFileName);
    }

    /// <summary>Resolved file for the Standard role: the user's override if one is set (see
    /// SetRoleOverride), otherwise the built-in default. Never the default when overridden, even
    /// if the overridden file has since gone missing - RuntimeResult failing loudly with a real
    /// path is more honest than silently falling back to a model the user deliberately moved away
    /// from.</summary>
    public static string StandardModel => CorporateMode.IsActive
        ? CorporateStandardModelPath()
        : PaRuXDataRoot.FindPortableDataRoot(AppContext.BaseDirectory) != null
            ? GetPortableOwnedRoleModel("standard") ?? FindBundledPortableModel()
                ?? Path.Combine(ModelDownloadService.ModelsDirectory, "missing-portable-starter.gguf")
            : GetRoleOverride("standard")
                ?? (File.Exists(DefaultStandardModel) ? DefaultStandardModel : FindInstalledDesktopFallbackModel() ?? DefaultStandardModel);

    internal static string? FindInstalledDesktopFallbackModel()
    {
        string[] dirs = new[] { ModelsPath, ModelDownloadService.ModelsDirectory }
            .Where(d => !string.IsNullOrWhiteSpace(d))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        string? bestPath = null;
        long bestSize = -1;
        foreach (string dir in dirs)
        {
            if (!Directory.Exists(dir)) continue;
            try
            {
                foreach (string file in Directory.EnumerateFiles(dir, "*.gguf", SearchOption.TopDirectoryOnly))
                {
                    string name = Path.GetFileName(file);
                    if (name.Contains("embed", StringComparison.OrdinalIgnoreCase)
                        || name.Contains("rerank", StringComparison.OrdinalIgnoreCase))
                        continue;
                    long len = new FileInfo(file).Length;
                    if (!CorporateModelImportPolicy.IsAcceptableModel(name, len)
                        || !CorporateModelImportPolicy.HasGgufHeader(file))
                        continue;
                    if (len > bestSize)
                    {
                        bestSize = len;
                        bestPath = file;
                    }
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return bestPath;
    }

    /// <summary>On a moved USB Portable, absolute paths recorded on the old
    /// machine are not allowed to reconnect to unrelated host models. If the
    /// same explicitly selected GGUF is carried inside PaRuXData/models, rebase
    /// its filename to the NEW portable root without rewriting user settings.</summary>
    public static string? GetPortableOwnedRoleModel(string role)
    {
        string? chosen = GetRoleOverride(role);
        if (string.IsNullOrWhiteSpace(chosen)) return null;
        try
        {
            string models = Path.GetFullPath(ModelDownloadService.ModelsDirectory);
            string name = Path.GetFileName(chosen);
            if (!PaRuXPathSafety.IsSimpleFileName(name)) return null;
            string localPath = Path.Combine(models, name);
            if (!File.Exists(localPath)) return null;
            if (!CorporateModelImportPolicy.IsAcceptableModel(name, new FileInfo(localPath).Length)
                || !CorporateModelImportPolicy.HasGgufHeader(localPath)) return null;
            return localPath;
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
        catch (ArgumentException) { return null; }
    }

    private static string CorporateStandardModelPath()
    {
        string? preferred = GetRoleOverride("standard");
        CorporateTextModelChoice selected = CorporateTextModelChoicePolicy.Resolve(
            null, preferred, FindBundledCorporateModel(), path =>
            {
                try
                {
                    return File.Exists(path) && CorporateModelImportPolicy.IsAcceptableModel(
                        Path.GetFileName(path), new FileInfo(path).Length)
                        && CorporateModelImportPolicy.HasGgufHeader(path);
                }
                catch (IOException) { return false; }
                catch (UnauthorizedAccessException) { return false; }
            });
        return selected.Path ?? DefaultStandardModel;
    }
    public static string UncensoredModel =>
        PaRuXDataRoot.FindPortableDataRoot(AppContext.BaseDirectory) != null
            ? GetPortableOwnedRoleModel("uncensored") ??
                Path.Combine(ModelDownloadService.ModelsDirectory, "missing-portable-uncensored.gguf")
            : GetRoleOverride("uncensored") ?? DefaultUncensoredModel;

    /// <summary>Null whenever the role is overridden: an arbitrary user-picked GGUF has no known
    /// matching vision projector, so StartTextAsync treats null here as "load this profile
    /// text-only" rather than failing startup over a vision file that was never going to exist for
    /// a model PaRuX didn't pick. Only the built-in default pairing is vision-capable for now.</summary>
    public static string? StandardVision => GetRoleOverride("standard") != null ||
        (PaRuXDataRoot.FindPortableDataRoot(AppContext.BaseDirectory) != null && FindBundledPortableModel() != null)
        ? null : GetBundledVisionProjectorForModel("standard", StandardModel);
    public static string? UncensoredVision => GetRoleOverride("uncensored") != null
        ? null : GetBundledVisionProjectorForModel("uncensored", UncensoredModel);

    internal const string StandardAssistantFileName = "Qwen3.5-4B-Q4_K_M.gguf";
    public static string SmallModel => ResolveAssistantModel(StandardAssistantFileName);
    // Media setup provisions this exact standard variant. A local portable role marker is not a media lane choice.
    internal enum MediaAssistantFileState { Missing, ReadableHeader, OccupiedUnusable }

    internal const string UnusableMediaAssistant = "The standard media assistant file is present but could not be read as a GGUF model. PaRuX did not replace it. Inspect or move it before running setup again.";

    internal static string StandardMediaAssistantModel => ObserveStandardMediaAssistant().Path;
    internal static bool IsStandardMediaAssistantInstalled => ObserveStandardMediaAssistant().State == MediaAssistantFileState.ReadableHeader;

    internal static (string Path, MediaAssistantFileState State) ObserveStandardMediaAssistant()
    {
        using FileStream? lease = OpenStandardMediaAssistant(out string path, out MediaAssistantFileState state);
        return (path, state);
    }

    internal static FileStream? OpenStandardMediaAssistant(out string path, out MediaAssistantFileState state)
    {
        string preferred = Path.Combine(ModelsPath, StandardAssistantFileName);
        FileStream? input = TryOpenMediaAssistant(preferred, out state);
        path = preferred;
        if (state != MediaAssistantFileState.Missing) return input;
        string managed = Path.Combine(ModelDownloadService.ModelsDirectory, StandardAssistantFileName);
        if (PathsEqual(preferred, managed)) return null;
        input = TryOpenMediaAssistant(managed, out state);
        if (state != MediaAssistantFileState.Missing) path = managed;
        return input;
    }

    private static FileStream? TryOpenMediaAssistant(string path, out MediaAssistantFileState state)
    {
        state = MediaAssistantFileState.OccupiedUnusable;
        FileStream? input = null;
        try
        {
            FileAttributes file;
            try { file = File.GetAttributes(path); }
            catch (FileNotFoundException) { state = MediaAssistantFileState.Missing; return null; }
            catch (DirectoryNotFoundException) { state = MediaAssistantFileState.Missing; return null; }
            if ((file & (FileAttributes.Directory | CorporatePackagePathObservation.UnavailableLocalPath)) != 0) return null;

            // Cheap refusal for a broken local installation, not a checksum, architecture
            // check, tensor decode, or substitute for the managed download receipt.
            input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            Span<byte> header = stackalloc byte[24];
            input.ReadExactly(header);
            uint version = BinaryPrimitives.ReadUInt32LittleEndian(header[4..8]);
            ulong tensors = BinaryPrimitives.ReadUInt64LittleEndian(header[8..16]);
            ulong metadata = BinaryPrimitives.ReadUInt64LittleEndian(header[16..24]);
            ulong remaining = (ulong)Math.Max(0, input.Length - header.Length);
            if (!header[..4].SequenceEqual("GGUF"u8) || version is not (2 or 3)
                || tensors == 0 || metadata == 0 || tensors > remaining / 32
                || metadata > (remaining - tensors * 32) / 12)
                return null;
            state = MediaAssistantFileState.ReadableHeader;
            var validated = input;
            input = null;
            return validated;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        { return null; }
        finally { input?.Dispose(); }
    }
    public static string SmallUncensoredModel => ResolveAssistantModel("Qwen3.5-4B-Uncensored-Q4_K_M.gguf");

    /// <summary>The Local AI root's models folder wins; otherwise PaRuX's managed download folder, where the guided media setup
    /// and the Model Hub put downloaded files on a clean install. Absent in both, the Local AI root path is returned so errors
    /// name the expected location.</summary>
    private static string ResolveAssistantModel(string fileName, bool allowPortableRoleFallback = true)
    {
        string inRoot = Path.Combine(ModelsPath, fileName);
        if (File.Exists(inRoot)) return inRoot;
        string managed = Path.Combine(ModelDownloadService.ModelsDirectory, fileName);
        if (File.Exists(managed)) return managed;
        // A new Standard Portable can ship a small starter instead of several
        // heavyweight role-specific weights. Do not inherit host models or guess
        // a projector for the text-only packaged starter.
        return allowPortableRoleFallback && PaRuXDataRoot.FindPortableDataRoot(AppContext.BaseDirectory) != null
            ? FindBundledPortableModel() ?? inRoot : inRoot;
    }

    /// <summary>The bundled 4B pair exists only for the explicit no-heavy-GPU/media fallback
    /// paths. It must never be persisted as the user's primary Standard role.</summary>
    public static bool IsFallbackOnlyModel(string modelPath) =>
        PathsEqual(modelPath, SmallModel) || PathsEqual(modelPath, SmallUncensoredModel);

    // ---- Generic small-dictionary override persistence, shared by the text-model role
    // overrides below and the media-checkpoint overrides further down. Each caller gets its own
    // file and its own in-memory cache (keyed by the file path itself, so two different override
    // kinds never collide even though the load/save logic is identical). ----
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Dictionary<string, string>>
        _overrideCaches = new(StringComparer.OrdinalIgnoreCase);

    internal static Dictionary<string, string> LoadOverrides(string path)
    {
        return _overrideCaches.GetOrAdd(path, static cachePath =>
        {
            try
            {
                return File.Exists(cachePath)
                    ? JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(cachePath)) ?? new()
                    : new();
            }
            catch { return new(); }
        });
    }

    private static Dictionary<string, string> ReadOverridesFromDiskOrCache(string path)
    {
        if (TryReadJsonDictionary(path, out Dictionary<string, string>? fresh))
            return fresh ?? new Dictionary<string, string>();
        return LoadOverrides(path);
    }

    private static void SaveOverrides(string path, Dictionary<string, string> overrides)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        // Crash-safe: a torn write would read back as "no overrides" and silently drop a user's pin.
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                byte[] bytes = System.Text.Encoding.UTF8.GetBytes(JsonSerializer.Serialize(overrides));
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush(flushToDisk: true);
            }
            // A transient sharing violation (antivirus/indexer/backup reader) must not lose a pin write.
            for (int attempt = 0; ; attempt++)
            {
                try { File.Move(temp, path, overwrite: true); break; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempt < 5) { Thread.Sleep(30 * (attempt + 1)); }
            }
        }
        finally { try { if (File.Exists(temp)) File.Delete(temp); } catch (IOException) { } }
        _overrideCaches[path] = overrides;
    }

    /// <summary>
    /// Serializes the read-modify-write these override files are updated with.
    ///
    /// The copy-on-write shape (build a new dictionary, then swap the cache entry) makes readers
    /// safe without a lock, but it does nothing for two writers: assigning two different roles
    /// concurrently had both threads read the same starting dictionary, each add its own key, and
    /// the second write silently discard the first. That is a lost update to persisted user
    /// configuration, and it is reachable - POST /api/v1/models/roles/{role} and
    /// POST /api/v1/runtime/components/{id}/locate are ordinary concurrent HTTP handlers, and
    /// RuntimeInstallService writes the build-tag file from a background job.
    ///
    /// One lock rather than one per path: these are small, infrequent configuration writes, and
    /// per-path granularity would buy nothing measurable for real contention this low.
    /// </summary>
    private static readonly object OverrideWriteGate = ManualSelectionGate.Sync;

    /// <summary>Loads, mutates and saves under <see cref="OverrideWriteGate"/>. The mutation
    /// receives a private copy, so readers holding the previous dictionary are never disturbed;
    /// returning false means nothing changed and no write is performed.</summary>
    internal static void MutateOverrides(string path, Func<Dictionary<string, string>, bool> mutate)
    {
        lock (OverrideWriteGate)
        {
            // Start from the file, not the per-process cache: another process may have written since this cache
            // entry was filled, and a cache-based read-modify-write would silently drop that process's pin.
            var working = new Dictionary<string, string>(ReadOverridesFromDiskOrCache(path), StringComparer.Ordinal);
            if (!mutate(working)) return;
            SaveOverrides(path, working);
        }
    }

    private static bool PathsEqual(string a, string b)
    {
        try { return string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase); }
        catch { return string.Equals(a, b, StringComparison.OrdinalIgnoreCase); }
    }

    private static string RoleOverridesPath => Path.Combine(
        PaRuX.Contracts.PaRuXDataRoot.Path, "model-role-overrides.json");

    internal static string CorporateChatRecoveryOverridePath => RoleOverridesPath;

    // CorporateChatRecovery already holds ManualSelectionGate and verified the
    // exact current file. Use the existing atomic writer and cache publication.
    internal static void SaveReviewedCorporateChatRecovery(string path, Dictionary<string, string> roles)
    {
        if (!Monitor.IsEntered(OverrideWriteGate) || !CorporateMode.IsActive
            || !string.Equals(path, RoleOverridesPath, StringComparison.Ordinal))
            throw new InvalidDataException("Corporate Chat recovery no longer owns its save boundary.");
        SaveOverrides(path, roles);
    }

    /// <summary>Per-model context choices, written by <see cref="ContextPreferenceStore"/>. Its own
    /// file rather than a section of the role overrides: a context preference outlives any role
    /// assignment, and a model can carry one without being assigned to a role at all.</summary>
    internal static string ContextPreferencesPath => Path.Combine(
        PaRuX.Contracts.PaRuXDataRoot.Path, "model-context-preferences.json");

    /// <summary>The full set of role keys the text-model role system accepts, generalized from
    /// the original "standard"/"uncensored" pair per the directive's 16-role taxonomy (the
    /// remaining roles - IMAGE/IMAGE_EDIT/VIDEO/3D/STT/TTS/EMBEDDING/RERANKER - are backed by
    /// different mechanisms; see PaRuX.Contracts.ModelRoleCatalog). Only "standard" and
    /// "uncensored" have a built-in default file; the rest start unassigned (GetRoleOverride
    /// returns null, and there is no fallback) until a user explicitly assigns one.</summary>
    public static readonly string[] KnownTextRoles =
        { "standard", "uncensored", "fast", "reasoning", "planner", "coding", "reviewer", "vision" };

    /// <summary>"main" is the directive's name for the role this codebase already calls
    /// "standard" - accepted as an input alias so the API/UI can speak the new taxonomy without
    /// orphaning any real, already-persisted model-role-overrides.json entry keyed "standard".
    /// Returns null (not throwing) for a name outside KnownTextRoles so callers can decide how to
    /// report an unknown role.</summary>
    public static string? NormalizeTextRole(string role)
    {
        string trimmed = (role ?? string.Empty).Trim().ToLowerInvariant();
        if (trimmed == "main") trimmed = "standard";
        return Array.IndexOf(KnownTextRoles, trimmed) >= 0 ? trimmed : null;
    }

    /// <summary>Known role keys: any of <see cref="KnownTextRoles"/> (accepts the "main" alias).
    /// Returns null when that role has never been overridden, or is unknown.</summary>
    public static string? GetRoleOverride(string role)
    {
        string? normalized = NormalizeTextRole(role);
        if (normalized is null || ReadStoredRoleOverride(normalized) is not { } value) return null;
        if (CorporatePortableRolePin.IsToken(value))
            return normalized == "standard" && CorporateMode.IsActive
                ? CorporatePortableRolePin.Resolve(ModelDownloadService.ModelsDirectory, value) : null;
        return normalized == "standard" && !CorporateMode.IsActive && IsFallbackOnlyModel(value) ? null : value;
    }

    private static string? ReadStoredRoleOverride(string normalized) =>
        LoadOverrides(RoleOverridesPath).TryGetValue(normalized, out string? value) && !string.IsNullOrWhiteSpace(value)
            ? value : null;

    internal static bool HasRecordedRoleOverride(string role)
    {
        string? normalized = NormalizeTextRole(role);
        if (normalized is null) return false;
        string? stored = ReadStoredRoleOverride(normalized);
        return (stored is not null && CorporatePortableRolePin.IsToken(stored)) || GetRoleOverride(normalized) is not null;
    }

    internal static bool TryReadCorporatePortableChatPin(out string? path)
    {
        path = null;
        if (!CorporateMode.IsActive || ReadStoredRoleOverride("standard") is not { } value
            || !CorporatePortableRolePin.IsToken(value)) return false;
        path = CorporatePortableRolePin.Resolve(ModelDownloadService.ModelsDirectory, value);
        return true;
    }

    internal static bool CorporatePortableChatPinUnavailable() =>
        TryReadCorporatePortableChatPin(out string? path) && path is null;

    internal const string CorporatePortableChatPinRecovery =
        "The saved portable Chat model is unavailable in this library. Reconnect its library or select the intended model in Model Hub. No replacement was started. / "
        + "Il modello Chat portable salvato non è disponibile in questa libreria. Ricollega la sua libreria o seleziona il modello nel Centro modelli. Nessun sostituto è stato avviato.";

    /// <summary>The file currently backing a role, or null if unassigned. Unlike
    /// <see cref="StandardModel"/>/<see cref="UncensoredModel"/> (which always resolve to a real
    /// file via the built-in default), the newer roles have no default - returning null here is
    /// the honest "nothing assigned yet" state, not a fabricated fallback.</summary>
    public static string? GetRoleModelPathOrNull(string role)
    {
        string? normalized = NormalizeTextRole(role);
        return normalized switch
        {
            null => null,
            "standard" when TryReadCorporatePortableChatPin(out string? portable) => portable,
            "standard" => StandardModel,
            "uncensored" => UncensoredModel,
            _ => GetRoleOverride(normalized)
        };
    }

    /// <summary>Returns a built-in projector only when the requested role/model pair is the
    /// matching bundled model. This deliberately depends on the requested path, not the persisted
    /// role override, so one-off loads retain the correct projector without changing preferences.</summary>
    public static string? GetBundledVisionProjectorForModel(string role, string modelPath)
    {
        string? normalized = NormalizeTextRole(role);
        if (normalized == null) return null;
        VisionProjectorManifest.BundledRoleModel? pair = VisionProjectorManifest.Default.BundledPairForRole(normalized);
        if (pair == null || !PathsEqual(modelPath, Path.Combine(ModelsPath, pair.ModelFileName))) return null;
        return Path.Combine(ModelsPath, "multimodal", pair.ProjectorFileName);
    }

    /// <summary>Persists which real GGUF file backs a role from now on.</summary>
    public static void SetRoleOverride(string role, string modelPath, string origin = RoleOverrideOrigin.User)
    {
        if (origin != RoleOverrideOrigin.User && origin != RoleOverrideOrigin.AutoAssigned)
            throw new InvalidDataException("Unknown role override origin.");
        string? normalized = NormalizeTextRole(role);
        if (normalized == null)
            throw new InvalidDataException("Unknown role \"" + role + "\". Known roles: " + string.Join(", ", KnownTextRoles) + ".");
        if (string.IsNullOrWhiteSpace(modelPath) || !File.Exists(modelPath))
            throw new InvalidDataException("The selected model file does not exist.");
        if (!string.Equals(Path.GetExtension(modelPath), ".gguf", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Only .gguf model files can be assigned to a role.");
        if (normalized == "standard" && !CorporateMode.IsActive && IsFallbackOnlyModel(modelPath))
            throw new InvalidDataException("Qwen3.5-4B is a fallback-only model and cannot replace the Qwen3.8-27B Standard profile.");

        using (ManualSelectionGate.WriteLease writeLease = ManualSelectionGate.AcquireWrite())
            SetRoleOverrideUnderLease(normalized, modelPath, origin);
        // Observers (automatic tuning) run after the lease is released; a failing observer never fails the assignment.
        try { RoleModelAssigned?.Invoke(normalized, modelPath); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { System.Diagnostics.Trace.TraceWarning("Role assignment observer failed: " + ex.Message); }
    }

    /// <summary>Raised after a role is pointed at a real GGUF file (role, path). Used to queue the automatic per-PC tuning.</summary>
    internal static event Action<string, string>? RoleModelAssigned;

    private static void SetRoleOverrideUnderLease(string normalized, string modelPath, string origin)
    {
        string? defaultPath = normalized == "uncensored" ? DefaultUncensoredModel : normalized == "standard" ? DefaultStandardModel : null;
        if (defaultPath != null && PathsEqual(modelPath, defaultPath))
        {
            ClearRoleOverrideUnderLease(normalized);
            return;
        }

        string stored = normalized == "standard" && origin == RoleOverrideOrigin.User && CorporateMode.IsActive
            ? CorporatePortableRolePin.EncodeManagedChoice(ModelDownloadService.ModelsDirectory, modelPath) ?? modelPath
            : modelPath;
        lock (OverrideWriteGate)
        {
            // Origin first: a crash between the two writes then leaves an override that is at worst labelled
            // more strictly (user), never a user pin labelled as auto-assigned.
            MutateOverrides(RoleOverrideOriginsPath, working => { working[normalized] = OriginTag(origin, stored); return true; });
            MutateOverrides(RoleOverridesPath, working => { working[normalized] = stored; return true; });
        }
    }

    /// <summary>
    /// Origin bound to the override VALUE ("origin:hash(path)"): restoring or editing only the sidecar, or
    /// replacing only the override file, can never make a user pin read as auto-assigned. A bare legacy
    /// label or any hash mismatch has unknown provenance and stays pinned (fail closed).
    /// </summary>
    internal static string OriginTag(string origin, string modelPath)
    {
        string normalized;
        if (CorporatePortableRolePin.IsToken(modelPath)) normalized = modelPath;
        else
        {
            try { normalized = Path.GetFullPath(modelPath).ToLowerInvariant(); }
            catch (Exception) { normalized = modelPath.ToLowerInvariant(); }
        }
        return origin + ":" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(normalized)))[..32].ToLowerInvariant();
    }

    internal static bool IsAutoAssignedTag(string? tag, string? currentOverridePath) =>
        tag is not null && currentOverridePath is not null
        && string.Equals(tag, OriginTag(RoleOverrideOrigin.AutoAssigned, currentOverridePath), StringComparison.Ordinal);

    internal static string RoleOverrideOriginsPath => Path.Combine(
        PaRuX.Contracts.PaRuXDataRoot.Path, "model-role-override-origins.json");

    /// <summary>"user", "auto-assigned", or "unknown-legacy" for an existing override. Null when the role has no override.</summary>
    public static string? GetRoleOverrideOrigin(string role)
    {
        string? normalized = NormalizeTextRole(role);
        if (normalized is null) return null;
        string? stored = ReadStoredRoleOverride(normalized);
        return GetRoleOverrideOrigin(normalized, stored is not null && CorporatePortableRolePin.IsToken(stored)
            ? stored : GetRoleOverride(normalized));
    }

    private static string? GetRoleOverrideOrigin(string normalized, string? currentOverridePath)
    {
        if (currentOverridePath is null) return null;
        if (!LoadOverrides(RoleOverrideOriginsPath).TryGetValue(normalized, out string? tag))
            return RoleOverrideOrigin.UnknownLegacy;
        if (IsAutoAssignedTag(tag, currentOverridePath)) return RoleOverrideOrigin.AutoAssigned;
        return string.Equals(tag, OriginTag(RoleOverrideOrigin.User, currentOverridePath), StringComparison.Ordinal)
            ? RoleOverrideOrigin.User
            : RoleOverrideOrigin.UnknownLegacy;
    }

    /// <summary>
    /// Auto-assignment: never replaces an override the user (or legacy data) owns. Returns false with a bounded
    /// reason when skipped or rejected; true when the auto-assigned override was written.
    /// </summary>
    public static bool TrySetAutoAssignedRoleOverride(string role, string modelPath, out string? skippedReason)
    {
        skippedReason = null;
        string? normalized = NormalizeTextRole(role);
        if (normalized is null) { skippedReason = "unknown_role"; return false; }
        try
        {
            using ManualSelectionGate.WriteLease writeLease = ManualSelectionGate.AcquireWrite();
            lock (OverrideWriteGate)
            {
                if (HasRecordedRoleOverride(normalized))
                {
                    string? currentOrigin = GetRoleOverrideOrigin(normalized);
                    if (currentOrigin != RoleOverrideOrigin.AutoAssigned)
                    {
                        skippedReason = currentOrigin == RoleOverrideOrigin.UnknownLegacy
                            ? RoleOverrideOrigin.UnknownLegacyReason
                            : "user_override_kept";
                        return false;
                    }
                }
                try
                {
                    ValidateRoleOverrideTarget(normalized, modelPath);
                    SetRoleOverrideUnderLease(normalized, modelPath, RoleOverrideOrigin.AutoAssigned);
                    return true;
                }
                catch (InvalidDataException) { skippedReason = "model_not_assignable"; return false; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                { skippedReason = "override_not_saved"; return false; }
            }
        }
        catch (ManualSelectionGateBusyException exception)
        { skippedReason = exception.Code; return false; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            // The lease itself can fail (unwritable data root, denied lock file, reparse-point lock). Report the
            // role as skipped like the write path does instead of aborting the whole auto-assignment run.
            skippedReason = "override_not_saved";
            return false;
        }
    }

    private static void ValidateRoleOverrideTarget(string normalized, string modelPath)
    {
        if (string.IsNullOrWhiteSpace(modelPath) || !File.Exists(modelPath))
            throw new InvalidDataException("The selected model file does not exist.");
        if (!string.Equals(Path.GetExtension(modelPath), ".gguf", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Only .gguf model files can be assigned to a role.");
        if (normalized == "standard" && IsFallbackOnlyModel(modelPath))
            throw new InvalidDataException("Qwen3.5-4B is a fallback-only model and cannot replace the Qwen3.8-27B Standard profile.");
    }

    /// <summary>
    /// Authoritative, uncached disk read of whether a USER-origin override pins <paramref name="normalizedRole"/>:
    /// null (none / only auto-assigned), "manual_pin_role_override", or "manual_pin_unreadable" when the state
    /// cannot be trusted. An IOException is retried a bounded number of times before it is treated as unreadable.
    /// </summary>
    internal static string? UserRoleOverridePinReason(string normalizedRole, string? overridesPath = null,
        string? originsPath = null)
    {
        const string Unreadable = "manual_pin_unreadable";
        if (!TryReadJsonDictionary(overridesPath ?? RoleOverridesPath, out Dictionary<string, string>? overrides))
            return Unreadable;
        if (overrides is null || !overrides.TryGetValue(normalizedRole, out string? value) || string.IsNullOrWhiteSpace(value))
            return null;
        if (!TryReadJsonDictionary(originsPath ?? RoleOverrideOriginsPath, out Dictionary<string, string>? origins))
            return Unreadable;
        return origins is not null && origins.TryGetValue(normalizedRole, out string? tag)
            && IsAutoAssignedTag(tag, value) ? null : "manual_pin_role_override";
    }

    private static bool TryReadJsonDictionary(string path, out Dictionary<string, string>? result)
    {
        result = null;
        for (int attempt = 0; attempt < 4; attempt++)
        {
            try
            {
                if (!File.Exists(path)) return true;
                result = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path));
                return result is not null;
            }
            catch (JsonException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
            catch (IOException) { Thread.Sleep(40); }
        }
        return false;
    }

    public static void ClearRoleOverride(string role)
    {
        string? normalized = NormalizeTextRole(role);
        if (normalized == null) return;
        using ManualSelectionGate.WriteLease writeLease = ManualSelectionGate.AcquireWrite();
        ClearRoleOverrideUnderLease(normalized);
    }

    private static void ClearRoleOverrideUnderLease(string normalized)
    {
        lock (OverrideWriteGate)
        {
            MutateOverrides(RoleOverridesPath, working => working.Remove(normalized));
            MutateOverrides(RoleOverrideOriginsPath, working => working.Remove(normalized));
        }
    }

    private static string CandidatePoolPath => Path.Combine(
        PaRuX.Contracts.PaRuXDataRoot.Path, "model-role-candidate-pools.json");

    private static Dictionary<string, List<string>>? _candidatePoolCache;

    private static Dictionary<string, List<string>> LoadCandidatePools()
    {
        if (_candidatePoolCache != null) return _candidatePoolCache;
        Dictionary<string, List<string>> loaded;
        try
        {
            loaded = File.Exists(CandidatePoolPath)
                ? JsonSerializer.Deserialize<Dictionary<string, List<string>>>(File.ReadAllText(CandidatePoolPath)) ?? new()
                : new();
        }
        catch { loaded = new(); }
        _candidatePoolCache = loaded;
        return loaded;
    }

    private static void SaveCandidatePools(Dictionary<string, List<string>> pools)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(CandidatePoolPath)!);
        File.WriteAllText(CandidatePoolPath, JsonSerializer.Serialize(pools));
        _candidatePoolCache = pools;
    }

    /// <summary>Change stamp of the persisted files that decide which GGUFs are role candidates and which one backs each role
    /// (candidate pools, role overrides and their origins) plus the model folders; see <see cref="RoutingStamp"/>.</summary>
    internal static long RoutingInputsStamp() => RoutingStamp.Combine(
        RoutingStamp.OfFile(CandidatePoolPath),
        RoutingStamp.OfFile(RoleOverridesPath),
        RoutingStamp.OfFile(RoleOverrideOriginsPath),
        RoutingStamp.OfDirectory(ModelsPath));

    public static List<string> ListCandidates(string role)
    {
        string? normalized = NormalizeTextRole(role);
        if (normalized == null) return new List<string>();

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<string>();
        void AddIfReal(string? path)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return;
            if (seen.Add(Path.GetFullPath(path))) result.Add(path);
        }

        if (LoadCandidatePools().TryGetValue(normalized, out List<string>? pool))
            foreach (string path in pool) AddIfReal(path);
        AddIfReal(GetRoleModelPathOrNull(normalized));
        return result;
    }

    public static void AddCandidate(string role, string modelPath)
    {
        string? normalized = NormalizeTextRole(role);
        if (normalized == null)
            throw new InvalidDataException("Unknown role \"" + role + "\". Known roles: " + string.Join(", ", KnownTextRoles) + ".");
        if (string.IsNullOrWhiteSpace(modelPath) || !File.Exists(modelPath))
            throw new InvalidDataException("The selected model file does not exist.");
        if (!string.Equals(Path.GetExtension(modelPath), ".gguf", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Only a .gguf model file can be added as a candidate.");
        if (normalized == "standard" && IsFallbackOnlyModel(modelPath))
            throw new InvalidDataException("Qwen3.5-4B is a fallback-only model and cannot be a Standard-role candidate.");

        lock (OverrideWriteGate)
        {
            Dictionary<string, List<string>> pools = LoadCandidatePools();
            List<string> existing = pools.TryGetValue(normalized, out List<string>? found) ? new List<string>(found) : new List<string>();
            if (!existing.Any(p => PathsEqual(p, modelPath))) existing.Add(modelPath);
            Dictionary<string, List<string>> updated = new(pools) { [normalized] = existing };
            SaveCandidatePools(updated);
        }
    }

    public static void RemoveCandidate(string role, string modelPath)
    {
        string? normalized = NormalizeTextRole(role);
        if (normalized == null) return;
        lock (OverrideWriteGate)
        {
            Dictionary<string, List<string>> pools = LoadCandidatePools();
            if (!pools.TryGetValue(normalized, out List<string>? existing)) return;
            List<string> updated = existing.Where(p => !PathsEqual(p, modelPath)).ToList();
            Dictionary<string, List<string>> saved = new(pools) { [normalized] = updated };
            SaveCandidatePools(saved);
        }
    }

    private static string DefaultConfigRoot => PaRuX.Contracts.PaRuXDataRoot.Path;

    public static Dictionary<string, string> ExportBackupConfig(string? root = null)
    {
        string configRoot = root ?? DefaultConfigRoot;
        var result = new Dictionary<string, string>();
        void AddIfExists(string key, string fileName)
        {
            string path = Path.Combine(configRoot, fileName);
            if (ReadBackupConfigBytes(path, requireOwner: false) is { } bytes)
            {
                using var reader = new StreamReader(new MemoryStream(bytes, writable: false));
                result[key] = reader.ReadToEnd();
            }
        }
        AddIfExists("role-overrides", "model-role-overrides.json");
        // The origin sidecar is bound to the override values; the two are backed up and restored as one unit.
        AddIfExists("role-override-origins", "model-role-override-origins.json");
        AddIfExists("media-checkpoint-overrides", "media-checkpoint-overrides.json");
        AddIfExists("candidate-pools", "model-role-candidate-pools.json");
        AddIfExists("role-adapters", "model-role-adapters.json");
        AddIfExists("component-locations", "component-locations.json");
        AddIfExists("component-skips", "component-skips.json");
        return result;
    }

    public static void ValidateBackupConfig(Dictionary<string, string> payload)
    {
        void RequireObject<T>(string key)
        {
            if (payload.TryGetValue(key, out string? json)
                && (json == null || JsonSerializer.Deserialize<Dictionary<string, T>>(json) == null))
                throw new JsonException("Role configuration entries must contain JSON objects.");
        }

        RequireObject<string>("role-overrides");
        RequireObject<string>("role-override-origins");
        RequireObject<string>("media-checkpoint-overrides");
        RequireObject<List<string>>("candidate-pools");
        RequireObject<string>("role-adapters");
        RequireObject<string>("component-locations");
        RequireObject<string>("component-skips");
    }

    public static void ImportBackupConfig(Dictionary<string, string> payload, string? root = null) =>
        ImportBackupConfig(payload, root, registerUndo: null);

    internal static void ImportBackupConfig(Dictionary<string, string> payload, string? root,
        Action<BackupConfigUndo>? registerUndo)
    {
        string configRoot = root ?? DefaultConfigRoot;
        using ManualSelectionGate.WriteLease lease = ManualSelectionGate.AcquireWrite(configRoot);
        var changes = new List<BackupConfigChange>();
        void Stage(string key, string fileName)
        {
            if (payload.TryGetValue(key, out string? json) && !string.IsNullOrEmpty(json))
            {
                if (System.Text.Encoding.UTF8.GetByteCount(json) > MaxBackupConfigBytes)
                    throw new InvalidDataException("A backup role configuration file is too large to restore safely.");
                string path = Path.Combine(configRoot, fileName);
                changes.Add(new BackupConfigChange(path, ReadBackupConfigBytes(path), System.Text.Encoding.UTF8.GetBytes(json)));
            }
        }

        Stage("role-overrides", "model-role-overrides.json");
        if (payload.ContainsKey("role-overrides"))
        {
            // Absence of the origins sidecar in an older backup removes any stale local origins.
            if (payload.ContainsKey("role-override-origins")) Stage("role-override-origins", "model-role-override-origins.json");
            else
            {
                string path = Path.Combine(configRoot, "model-role-override-origins.json");
                changes.Add(new BackupConfigChange(path, ReadBackupConfigBytes(path), null));
            }
        }
        Stage("media-checkpoint-overrides", "media-checkpoint-overrides.json");
        Stage("candidate-pools", "model-role-candidate-pools.json");
        Stage("role-adapters", "model-role-adapters.json");
        Stage("component-locations", "component-locations.json");
        Stage("component-skips", "component-skips.json");

        var undo = new BackupConfigUndo(configRoot);
        registerUndo?.Invoke(undo);
        try
        {
            foreach (BackupConfigChange change in changes)
            {
                if (SameBackupConfigBytes(change.Before, change.After)) continue;
                WriteBackupConfigBytes(change.Path, change.After);
                undo.Record(change);
            }
        }
        finally { InvalidateBackupConfigCaches(); }
    }

    internal sealed record BackupConfigChange(string Path, byte[]? Before, byte[]? After);

    /// <summary>Process-local undo for only the files the forward restore actually changed.
    /// Original bytes are captured from the live machine, not interpreted as archive input.</summary>
    internal sealed class BackupConfigUndo(string root)
    {
        private readonly List<BackupConfigChange> _applied = [];
        internal void Record(BackupConfigChange change) => _applied.Add(change);

        internal void Restore()
        {
            if (_applied.Count == 0) return;
            using ManualSelectionGate.WriteLease lease = ManualSelectionGate.AcquireWrite(root);
            // Compare every owned result before writing any of the coupled role/origins state.
            // Do not replace new user changes just because they happened during a failed backup.
            foreach (BackupConfigChange change in _applied)
                if (!SameBackupConfigBytes(ReadBackupConfigBytes(change.Path), change.After))
                    throw new IOException("Local AI role configuration changed after restore started; it was not overwritten by rollback.");

            try
            {
                foreach (BackupConfigChange change in _applied)
                    WriteBackupConfigBytes(change.Path, change.Before);
            }
            finally { InvalidateBackupConfigCaches(); }
        }
    }

    private static bool SameBackupConfigBytes(byte[]? a, byte[]? b) =>
        a == null ? b == null : b != null && a.AsSpan().SequenceEqual(b);

    private const int MaxBackupConfigBytes = 4 * 1024 * 1024;

    internal static byte[]? ReadBackupConfigBytes(string path, bool requireOwner = true)
    {
        try
        {
            using FileStream stream = OpenRegularBackupConfig(path, requireOwner);
            if (stream.Length > MaxBackupConfigBytes)
                throw new IOException("A local role configuration file is too large to safely capture for rollback.");
            var bytes = new byte[checked((int)stream.Length)];
            stream.ReadExactly(bytes);
            if (stream.ReadByte() != -1)
                throw new IOException("A local role configuration file changed during backup capture.");
            return bytes;
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    private static FileStream OpenRegularBackupConfig(string path, bool requireOwner)
    {
        FileAttributes attrs = File.GetAttributes(path);
        if ((attrs & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
            throw new IOException("A local role configuration path is not a regular file.");
        if (OperatingSystem.IsWindows())
        {
            if (requireOwner) CheckWindowsBackupConfigOwner(path, newStagingFile: false);
            return File.OpenRead(path);
        }
        if (!OperatingSystem.IsLinux() || RuntimeInformation.ProcessArchitecture is not (Architecture.X64 or Architecture.Arm64))
            throw new IOException("This platform cannot verify that local role configuration is a regular file.");

        // Same Linux UAPI as the scoped save reader: precheck the path and verify the opened inode,
        // using nonblocking/no-follow open so a special file cannot block an undo capture.
        try
        {
            RequireLinuxConfigFile(-100, path, 0x100, requireOwner); // AT_FDCWD, AT_SYMLINK_NOFOLLOW
            int fd = OpenLinuxConfig(path, 0x800 | 0x20000 | 0x80000); // NONBLOCK, NOFOLLOW, CLOEXEC (x64/arm64)
            if (fd < 0)
            {
                if (Marshal.GetLastPInvokeError() == 2) throw new FileNotFoundException();
                throw new IOException("A local role configuration file could not be opened safely.");
            }
            var handle = new SafeFileHandle((IntPtr)fd, ownsHandle: true);
            try
            {
                RequireLinuxConfigFile(fd, string.Empty, 0x1000, requireOwner); // AT_EMPTY_PATH
                return new FileStream(handle, FileAccess.Read, bufferSize: 4096, isAsync: false);
            }
            catch { handle.Dispose(); throw; }
        }
        catch (EntryPointNotFoundException ex)
        {
            throw new IOException("Regular-file verification is unavailable.", ex);
        }
    }

    [StructLayout(LayoutKind.Explicit, Size = 256)] // linux/stat.h statx ABI
    private struct LinuxConfigStat
    {
        [FieldOffset(0)] public uint Mask;
        [FieldOffset(20)] public uint Owner;
        [FieldOffset(28)] public ushort Mode;
    }

    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    private static extern int OpenLinuxConfig([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);

    [DllImport("libc", EntryPoint = "statx", SetLastError = true)]
    private static extern int StatLinuxConfig(int fd, [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        int flags, uint mask, out LinuxConfigStat stat);

    [DllImport("libc", EntryPoint = "geteuid")]
    private static extern uint EffectiveLinuxUser();

    private static void RequireLinuxConfigFile(int fd, string path, int flags, bool requireOwner)
    {
        const uint typeMask = 0x1, ownerMask = 0x8;
        uint required = requireOwner ? typeMask | ownerMask : typeMask;
        if (StatLinuxConfig(fd, path, flags, required, out LinuxConfigStat stat) != 0)
        {
            if (fd == -100 && Marshal.GetLastPInvokeError() == 2) throw new FileNotFoundException();
            throw new IOException("A local role configuration file could not be verified.");
        }
        if ((stat.Mask & required) != required || (stat.Mode & 0xf000) != 0x8000)
            throw new IOException("A local role configuration path is not a regular file.");
        if (requireOwner && stat.Owner != EffectiveLinuxUser())
            throw new IOException("A local role configuration file is not owned by the current user.");
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static void CheckWindowsBackupConfigOwner(string path, bool newStagingFile)
    {
        using WindowsIdentity identity = WindowsIdentity.GetCurrent();
        SecurityIdentifier owner = identity.User ?? throw new IOException("Could not determine the role config owner.");
        var info = new FileInfo(path);
        FileSecurity security = info.GetAccessControl(AccessControlSections.Owner);
        if (owner.Equals(security.GetOwner(typeof(SecurityIdentifier)))) return;
        if (!newStagingFile) throw new IOException("A local role configuration file is not owned by the current user.");

        // A Windows token can default its new-file owner to Administrators rather than its user.
        // This file is ours and still empty; establish its owner before writing any contents.
        security.SetOwner(owner);
        info.SetAccessControl(security);
    }

    private static void WriteBackupConfigBytes(string path, byte[]? bytes)
    {
        if (bytes == null) { File.Delete(path); return; }
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".restore-tmp";
        try
        {
            var create = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows())
                create.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            // Create empty and apply the existing private-file policy before any content is written.
            using (new FileStream(temp, create)) { }
            if (!LocalFileProtection.RestrictToCurrentUser(temp))
                throw new IOException("The role configuration staging file could not be made private.");
            if (OperatingSystem.IsWindows()) CheckWindowsBackupConfigOwner(temp, newStagingFile: true);
            using (var stream = new FileStream(temp, FileMode.Open, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temp, path, overwrite: true);
        }
        finally { try { File.Delete(temp); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
    }

    private static void InvalidateBackupConfigCaches()
    {
        _overrideCaches.Clear();
        _candidatePoolCache = null;
    }

    // ---- Managed component discovery: user-located paths for SYSTEM_DETECTED components ----
    private static string ComponentLocationsPath => Path.Combine(
        PaRuX.Contracts.PaRuXDataRoot.Path, "component-locations.json");

    private static bool IsManagedOnlyComponentId(string componentId) =>
        string.Equals(componentId, "python", StringComparison.OrdinalIgnoreCase)
        || string.Equals(componentId, "uv", StringComparison.OrdinalIgnoreCase);

    /// <summary>User-provided path for a genuinely USER_MANAGED component. PaRuX-owned Python/uv
    /// are hard-denied here as a second-line invariant below the API/ComponentInventory surface,
    /// so stale sidecar entries or future callers cannot silently re-enable a system fallback.</summary>
    public static string? GetComponentLocation(string componentId)
    {
        string id = (componentId ?? string.Empty).Trim();
        if (IsManagedOnlyComponentId(id)) return null;
        return LoadOverrides(ComponentLocationsPath).TryGetValue(id, out string? path) && !string.IsNullOrWhiteSpace(path) ? path : null;
    }

    public static void SetComponentLocation(string componentId, string path)
    {
        string id = (componentId ?? string.Empty).Trim();
        if (id.Length == 0) throw new InvalidDataException("Unknown component id.");
        if (IsManagedOnlyComponentId(id))
            throw new InvalidDataException(id + " is PaRuX-managed and cannot be bound to a user/system executable.");
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            throw new InvalidDataException("The selected path does not exist.");
        string fullPath = Path.GetFullPath(path);
        MutateOverrides(ComponentLocationsPath, working => { working[id] = fullPath; return true; });
    }

    public static void ClearComponentLocation(string componentId)
    {
        string id = (componentId ?? string.Empty).Trim();
        if (IsManagedOnlyComponentId(id)) return;
        MutateOverrides(ComponentLocationsPath, working => working.Remove(id));
    }

    private static string ComponentSkipsPath => Path.Combine(
        PaRuX.Contracts.PaRuXDataRoot.Path, "component-skips.json");

    public static bool IsComponentSkipped(string componentId)
    {
        string id = (componentId ?? string.Empty).Trim();
        return !IsManagedOnlyComponentId(id) && LoadOverrides(ComponentSkipsPath).ContainsKey(id);
    }

    public static void SetComponentSkipped(string componentId)
    {
        string id = (componentId ?? string.Empty).Trim();
        if (id.Length == 0) throw new InvalidDataException("Unknown component id.");
        if (IsManagedOnlyComponentId(id))
            throw new InvalidDataException(id + " is PaRuX-managed and cannot be skipped as an external prerequisite.");
        string stamp = DateTime.UtcNow.ToString("o");
        MutateOverrides(ComponentSkipsPath, working => { working[id] = stamp; return true; });
    }

    public static void ClearComponentSkipped(string componentId)
    {
        string id = (componentId ?? string.Empty).Trim();
        if (IsManagedOnlyComponentId(id)) return;
        MutateOverrides(ComponentSkipsPath, working => working.Remove(id));
    }

    // ---- LoRA-at-inference role adapter assignment ----
    private static string RoleAdapterPath => Path.Combine(
        PaRuX.Contracts.PaRuXDataRoot.Path, "model-role-adapters.json");

    public static string? GetRoleAdapter(string role)
    {
        string? normalized = NormalizeTextRole(role);
        if (normalized == null) return null;
        return LoadOverrides(RoleAdapterPath).TryGetValue(normalized, out string? path) && !string.IsNullOrWhiteSpace(path) ? path : null;
    }

    public static void SetRoleAdapter(string role, string adapterPath)
    {
        string? normalized = NormalizeTextRole(role);
        if (normalized == null)
            throw new InvalidDataException("Unknown role \"" + role + "\". Known roles: " + string.Join(", ", KnownTextRoles) + ".");
        if (string.IsNullOrWhiteSpace(adapterPath) || !File.Exists(adapterPath))
            throw new InvalidDataException("The selected adapter file does not exist.");
        if (!string.Equals(Path.GetExtension(adapterPath), ".gguf", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException(
                "Only a GGUF-format LoRA adapter can be attached at inference time. This file is not a .gguf - "
                + "if it came from Training Lab, convert it first with llama.cpp's convert_lora_to_gguf.py.");

        MutateOverrides(RoleAdapterPath, working => { working[normalized] = adapterPath; return true; });
    }

    public static void ClearRoleAdapter(string role)
    {
        string? normalized = NormalizeTextRole(role);
        if (normalized == null) return;
        MutateOverrides(RoleAdapterPath, working => working.Remove(normalized));
    }

    public static string UiConfig => Path.Combine(ConfigDir, "llama-ui.json");
    public static string ImageWorkflowTemplate => Path.Combine(ConfigDir, "z-image-smoke-api.json");
    public static string VideoWorkflowTemplate => Path.Combine(ConfigDir, "wan-video-smoke-api.json");
    /// <summary>Optional few-step Wan 2.2 TI2V 5B preset (FastWan distilled weights, 4 steps, cfg 1): ~3x faster clips, a different (not pixel-equal) video. Needs the converted FastWan file; the 20-step template stays the default.</summary>
    public static string VideoFastWorkflowTemplate => Path.Combine(ConfigDir, "wan-video-fast-api.json");
    public static string EditWorkflowTemplate => Path.Combine(ConfigDir, "flux2-klein-edit-api.json");
    public static string Img2ImgWorkflowTemplate => Path.Combine(ConfigDir, "z-image-img2img-api.json");
    public static string InpaintWorkflowTemplate => Path.Combine(ConfigDir, "z-image-inpaint-api.json");
    public static string UpscaleWorkflowTemplate => Path.Combine(ConfigDir, "upscale-api.json");

    internal static string ComfyModelFolderUnder(string root, string folder) => Path.Combine(ComfyAppUnder(root), "models", folder);
    public static string DiffusionModelsPath => ComfyModelFolderUnder(Root, "diffusion_models");

    /// <summary>ComfyUI's checkpoints folder: where single-file checkpoints (SDXL, FLUX.1 schnell; text encoders and VAE embedded) live.</summary>
    public static string CheckpointsPath => ComfyModelFolderUnder(Root, "checkpoints");

    /// <summary>The ComfyUI models folder that holds a family's main model, by the registry's main-loader folder.</summary>
    public static string MainModelFolderPath(string comfyFolder) =>
        string.Equals(comfyFolder, "checkpoints", StringComparison.Ordinal) ? CheckpointsPath : DiffusionModelsPath;

    /// <summary>The full path of an installed main model: diffusion_models first, then a recognised single-file checkpoint in checkpoints.
    /// When the file is in neither, the diffusion_models path is returned so callers report the usual "not installed" reason.</summary>
    public static string MainModelPath(string fileName)
    {
        string diffusion = Path.Combine(DiffusionModelsPath, fileName);
        if (File.Exists(diffusion)) return diffusion;
        string checkpoint = Path.Combine(CheckpointsPath, fileName);
        return File.Exists(checkpoint) && IsRecognisedCheckpointFile(checkpoint) ? checkpoint : diffusion;
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (long Length, DateTime WrittenUtc, bool Recognised)> CheckpointRecognition =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>True when a file in the checkpoints folder is a single-file checkpoint of a family PaRuX can run. The checkpoints folder
    /// also holds other things (the music model), which must not be offered as image models. The verdict is cached per size and write time.</summary>
    private static bool IsRecognisedCheckpointFile(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (info.Length <= 0 || !string.Equals(info.Extension, ".safetensors", StringComparison.OrdinalIgnoreCase)) return false;
            if (CheckpointRecognition.TryGetValue(path, out var cached) && cached.Length == info.Length && cached.WrittenUtc == info.LastWriteTimeUtc)
                return cached.Recognised;
            MediaCompanionRegistry registry = MediaCompanionRegistry.Shipped;
            MediaFamilyDetection detection = MediaFamilyDetector.DetectFile(path, registry);
            RegistryFamily? family = detection.FamilyId is null ? null : registry.FindFamily(detection.FamilyId);
            bool recognised = family is { IsSupported: true, MainLoader.Folder: "checkpoints" };
            CheckpointRecognition[path] = (info.Length, info.LastWriteTimeUtc, recognised);
            return recognised;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    public static List<string> ListDiffusionModelCheckpoints()
    {
        var names = new List<string>();
        try
        {
            if (Directory.Exists(DiffusionModelsPath))
                names.AddRange(Directory.EnumerateFiles(DiffusionModelsPath)
                    .Where(f => new FileInfo(f).Length > 0)
                    .Select(f => Path.GetFileName(f)!));
        }
        catch { names.Clear(); }
        try
        {
            if (Directory.Exists(CheckpointsPath))
                names.AddRange(Directory.EnumerateFiles(CheckpointsPath, "*.safetensors")
                    .Where(IsRecognisedCheckpointFile)
                    .Select(f => Path.GetFileName(f)!));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return names.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static string MediaCheckpointOverridesPath => Path.Combine(
        PaRuX.Contracts.PaRuXDataRoot.Path, "media-checkpoint-overrides.json");

    public static string? GetMediaCheckpointOverride(string type) =>
        LoadOverrides(MediaCheckpointOverridesPath).TryGetValue(type, out string? file) && !string.IsNullOrWhiteSpace(file) ? file : null;

    public static void SetMediaCheckpointOverride(string type, string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName) || !ListDiffusionModelCheckpoints().Contains(fileName, StringComparer.OrdinalIgnoreCase))
            throw new InvalidDataException("That checkpoint file was not found in the diffusion_models or checkpoints folder.");
        // Family gate: an override is saved only if this workflow can run the file's family. A wrong-family
        // file would otherwise fail late, inside ComfyUI.
        MediaCheckpointResolution.EnsureFamilyAllowed(type, MainModelPath(fileName));

        MutateOverrides(MediaCheckpointOverridesPath, working => { working[type] = fileName; return true; });
    }

    internal sealed record GuidedMediaOverrideSnapshot(string? Value, object? LocalWriteEpoch);

    internal static GuidedMediaOverrideSnapshot? ReadGuidedMediaOverride(string type)
    {
        lock (OverrideWriteGate)
        {
            string path = MediaCheckpointOverridesPath;
            Dictionary<string, string>? current = ReadGuidedMediaOverrides(path, type);
            if (current is null) return null;
            // Make an ordinary later cached read inert with respect to the write epoch.
            object localEpoch = _overrideCaches.GetOrAdd(path, current);
            return new(current.GetValueOrDefault(type), localEpoch);
        }
    }

    /// <summary>Guided setup uses a fresh process-gated compare-and-set, not the cached picker value.
    /// The caller holds the verified selected file while issuing this final commit.</summary>
    internal static bool TryCommitGuidedMediaOverride(string type, string fileName,
        GuidedMediaOverrideSnapshot prior, CancellationToken ct)
    {
        lock (OverrideWriteGate)
        {
            string path = MediaCheckpointOverridesPath;
            Dictionary<string, string>? current = ReadGuidedMediaOverrides(path, type);
            if (current is null || !ReferenceEquals(_overrideCaches.GetValueOrDefault(path), prior.LocalWriteEpoch)
                || !string.Equals(current.GetValueOrDefault(type), prior.Value, StringComparison.Ordinal))
                return false;
            current[type] = fileName;
            ct.ThrowIfCancellationRequested();
            SaveOverrides(path, current);
            return true;
        }
    }

    private static Dictionary<string, string>? ReadGuidedMediaOverrides(string path, string type)
    {
        const int maxBytes = 64 * 1024;
        var current = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (input.Length is <= 0 or > maxBytes) return null;
            byte[] bytes = new byte[(int)input.Length];
            input.ReadExactly(bytes);
            if (input.ReadByte() != -1) return null;
            using JsonDocument document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 2 });
            if (document.RootElement.ValueKind != JsonValueKind.Object) return null;
            foreach (JsonProperty property in document.RootElement.EnumerateObject())
            {
                if (property.Value.ValueKind != JsonValueKind.String
                    || property.Name.Equals(type, StringComparison.OrdinalIgnoreCase) && property.Name != type
                    || !current.TryAdd(property.Name, property.Value.GetString()!))
                    return null;
            }
            return current;
        }
        catch (FileNotFoundException) { return current; }
        catch (DirectoryNotFoundException) { return current; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        { return null; }
    }

    public static void ClearMediaCheckpointOverride(string type)
    {
        MutateOverrides(MediaCheckpointOverridesPath, working => working.Remove(type));
    }

    /// <summary>Test seam mirroring <see cref="ScopedRoot"/>: StateDir is a real, machine-global
    /// location (mode/active-role/PID/game-marker files) intentionally independent of Root's
    /// installation-directory resolution, so it needs its own async-local override rather than
    /// reusing ScopedRoot. Process-launched UI/integration tests use the
    /// PARUX_LOCALAI_STATE_DIR environment override from PaRuXLocalAiStateRoot. Without these seams,
    /// a hermetic test that starts/stops "runtime actions" (Ensure,
    /// GameStart/GameStop, role changes) reads and writes the operator's real
    /// %LOCALAPPDATA%\LocalAI\*.txt/*.json state files - observed on a physical run: an interactive
    /// GameStart/GameStop probe against the real app left a stray game-active.json marker that then
    /// made an unrelated, supposedly-isolated xUnit test see "a game is currently active" for real.</summary>
    private static readonly AsyncLocal<string?> ScopedStateDir = new();
    private static volatile string? _testStateDirFallback;

    internal static IDisposable UseStateDirForTests(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("A scoped state directory is required.", nameof(path));
        Directory.CreateDirectory(path);
        return new StateDirScope(path);
    }

    private sealed class StateDirScope : IDisposable
    {
        private readonly string? _previous;
        private bool _disposed;

        internal StateDirScope(string path)
        {
            _previous = ScopedStateDir.Value;
            ScopedStateDir.Value = path;
            _testStateDirFallback = path;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            ScopedStateDir.Value = _previous;
            _testStateDirFallback = _previous;
        }
    }

    public static string StateDir => ScopedStateDir.Value ?? _testStateDirFallback
        ?? PaRuX.Contracts.PaRuXLocalAiStateRoot.Path;

    private static readonly AsyncLocal<int?> ScopedTextPort = new();
    private static volatile int _testTextPortFallback;
    // The port the last text launch chose after skipping listeners that other programs hold. 0 means the preferred port.
    private static volatile int _chosenTextPort;

    /// <summary>The port the text runtime listens on: the port the last launch chose, else the preferred port. Health, ownership,
    /// the chat proxy and token counting all read this value, so a launch that moved off the preferred port is seen everywhere.</summary>
    internal static int TextPort => _chosenTextPort is > 0 and <= 65535 ? _chosenTextPort : PreferredTextPort;

    /// <summary>The port a launch tries first: the shipped 1234 unless a test seam says otherwise.</summary>
    internal static int PreferredTextPort => ScopedTextPort.Value ?? (_testTextPortFallback is > 0 and <= 65535
        ? _testTextPortFallback : 1234);

    /// <summary>Records the port a launch chose. The preferred port is stored as 0, so a free preferred port leaves TextPort unchanged.</summary>
    internal static void SetChosenTextPort(int port)
    {
        if (port is <= 0 or > 65535) throw new ArgumentOutOfRangeException(nameof(port));
        _chosenTextPort = port == PreferredTextPort ? 0 : port;
    }

    /// <summary>Isolates loopback runtime tests from a user's real listener without changing the
    /// shipped default port. The suite is serialized because this seam also supports in-process
    /// web-host execution contexts that cannot inherit the caller's AsyncLocal directly.</summary>
    internal static IDisposable UseTextPortForTests(int port)
    {
        if (port is <= 0 or > 65535) throw new ArgumentOutOfRangeException(nameof(port));
        return new TextPortScope(port);
    }

    private sealed class TextPortScope : IDisposable
    {
        private readonly int? _previous;
        private readonly int _previousFallback;
        private readonly int _previousChosen;
        private bool _disposed;

        internal TextPortScope(int port)
        {
            _previous = ScopedTextPort.Value;
            _previousFallback = _testTextPortFallback;
            _previousChosen = _chosenTextPort;
            ScopedTextPort.Value = port;
            _testTextPortFallback = port;
            _chosenTextPort = 0;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            ScopedTextPort.Value = _previous;
            _testTextPortFallback = _previousFallback;
            _chosenTextPort = _previousChosen;
        }
    }
    public static string ModeFile => Path.Combine(StateDir, "mode.txt");
    public static string TextProfileFile => Path.Combine(StateDir, "text-profile.txt");
    public static string GameMarkerFile => Path.Combine(StateDir, "game-active.json");
    public static string GamingUnloadedFile => Path.Combine(StateDir, "gaming-unloaded-text.json");
    public static string TextPidFile => Path.Combine(StateDir, "llama-server.pid");
    public static string MediaPidFile => Path.Combine(StateDir, "comfyui.pid");
    public static string ActiveProfileFile => Path.Combine(StateDir, "active-profile.txt");
    public static string ActiveRoleFile => Path.Combine(StateDir, "active-role.txt");
    public static string ActiveModelPathFile => Path.Combine(StateDir, "active-model-path.txt");
    public static string ActiveModelSha256File => Path.Combine(StateDir, "active-model-sha256.txt");
    public static string RuntimeInstallJobsFile => Path.Combine(StateDir, "runtime-install-jobs.json");

    /// <summary>The vision projector (--mmproj) the running text runtime was ACTUALLY launched
    /// with, or absent when it is serving text-only. Written by LocalAiProcessManager from the
    /// real argument list it hands to llama-server, never from what a role is configured to want:
    /// on a machine with no heavy GPU the flagship 27B+projector profile is deliberately replaced
    /// by the text-only 4B fallback, and anything that needs to send an image (Vision, Computer
    /// Use) must be able to see that substitution instead of trusting the role's configuration.
    /// </summary>
    public static string ActiveVisionProjectorFile => Path.Combine(StateDir, "active-vision-projector.txt");

    /// <summary>A LocalAI root is operationally configured when either managed text backend is
    /// present or ComfyUI is present. Vulkan is intentionally included: the zero-prerequisite MSI
    /// baseline is Vulkan, so a clean first launch must not remain stuck in "not configured" after
    /// the verified baseline bootstrap has installed llama-server.exe.</summary>
    public static bool LooksConfigured =>
        File.Exists(Path.Combine(RuntimeCudaPath, LlamaServerExecutable))
        || File.Exists(Path.Combine(RuntimeVulkanPath, LlamaServerExecutable))
        || File.Exists(ComfyMain);

    /// <summary>True once a user has explicitly picked a root via SetRoot (Settings), as opposed
    /// to the auto-detected default.</summary>
    public static bool IsExplicitlyConfigured => File.Exists(ConfigPath);

    private static string ResolveRoot()
    {
        // An extracted Portable is a sealed storage boundary: do not reattach
        // models or runtimes from the host's Documents folder or from a saved
        // absolute localai-paths.json inherited from another PC.
        string? portableData = PaRuXDataRoot.FindPortableDataRoot(AppContext.BaseDirectory);
        if (portableData != null) return Path.Combine(portableData, "LocalAI");

        try
        {
            if (File.Exists(ConfigPath))
            {
                PathsConfig? saved = JsonSerializer.Deserialize<PathsConfig>(File.ReadAllText(ConfigPath));
                if (saved != null && !string.IsNullOrWhiteSpace(saved.Root) && Directory.Exists(saved.Root))
                    return saved.Root;
            }
        }
        catch { /* fall through to auto-detect */ }

        string legacyCandidate = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "LocalAI");
        return PortableLocalAiRootPolicy.Resolve(
            PaRuX.Contracts.PaRuXDataRoot.Path,
            Environment.GetEnvironmentVariable("PARUX_DATA_ROOT"),
            legacyCandidate,
            Directory.Exists(Path.Combine(legacyCandidate, "runtime")) ||
            Directory.Exists(Path.Combine(legacyCandidate, "models")));
    }

    private sealed class PathsConfig
    {
        public string Root { get; set; } = string.Empty;
    }
}
