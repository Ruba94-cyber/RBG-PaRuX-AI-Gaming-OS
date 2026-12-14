using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;
using PaRuX.Contracts;

namespace PaRuX.Server;

/// <summary>Host facts that, together with the GPU inventory, identify the machine an evaluation
/// ran on. The CPU identity is a hash of the registry Identifier/ProcessorNameString (class
/// strings, no serial); nothing here is a path, user name, machine name or serial number, so the
/// resulting fingerprint is safe to persist and publish.</summary>
internal sealed record HostEvaluationFacts(string? CpuIdentifier, int LogicalProcessors, string? OsBuild)
{
    private const ushort AllProcessorGroups = 0xFFFF;

    internal static HostEvaluationFacts Current() => new(ReadCpuIdentifier(), ReadLogicalProcessors(), ReadOsBuild());

    private static int ReadLogicalProcessors()
    {
        try
        {
            // Environment.ProcessorCount is capped to one processor group (and affinity); the
            // fingerprint must describe the machine, so count every active logical processor.
            if (OperatingSystem.IsWindows())
            {
                uint n = GetActiveProcessorCount(AllProcessorGroups);
                if (n > 0 && n < int.MaxValue) return (int)n;
                return 0;
            }
            return Environment.ProcessorCount;
        }
        catch { return 0; }
    }

    private static string? ReadCpuIdentifier()
    {
        try
        {
            if (!OperatingSystem.IsWindows()) return null;
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                @"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
            string? id = key?.GetValue("Identifier") as string;
            string? name = key?.GetValue("ProcessorNameString") as string;
            if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(name)) return null;
            // Hashed, never stored: the brand string is a class label but need not be persisted raw.
            return "cpu-sha256:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
                id.Trim() + "|" + name.Trim() + "|" + RuntimeInformation.OSArchitecture))).ToLowerInvariant();
        }
        catch { return null; }
    }

    /// <summary>Major.Minor.Build only. The monthly UBR (cumulative-update revision) is deliberately
    /// excluded: GPU driver version is already fingerprinted, and no measured evidence shows UBR
    /// moves local inference performance, so including it would invalidate all evidence every
    /// Patch Tuesday for no demonstrated benefit. A feature-update build change still invalidates.</summary>
    private static string? ReadOsBuild()
    {
        try
        {
            Version v = Environment.OSVersion.Version;
            return v.Major <= 0 ? null : $"{v.Major}.{v.Minor}.{v.Build}";
        }
        catch { return null; }
    }

    [DllImport("kernel32.dll")]
    private static extern uint GetActiveProcessorCount(ushort groupNumber);
}

/// <summary>Result of building the evaluation hardware identity. When <see cref="Complete"/> is
/// false the fingerprint must not be used as evidence identity: the missing attestation is named
/// explicitly rather than silently hashed as an empty string.</summary>
internal sealed record EvaluationHardwareAttestation(
    string Fingerprint, bool Complete, IReadOnlyList<string> Unavailable)
{
    [System.Text.Json.Serialization.JsonIgnore]
    internal string? AdapterObservation { get; init; }
}

/// <summary>
/// Versioned (v2) evaluation hardware fingerprint. The "hw2-sha256:" prefix is the version; any
/// other prefix (notably the legacy "dxgi-sha256:" value that lacked driver/CPU/OS) is never equal
/// to a current fingerprint, so old persisted evidence mismatches (fails closed).
/// Included: per adapter vendor, device, dedicated VRAM and driver version; CPU identity hash;
/// logical processor count; OS build. Excluded on purpose (volatile or not performance identity):
/// shared and dedicated-system sizes (they follow the BIOS UMA carve-out / installed RAM and would
/// invalidate dGPU evidence when an iGPU setting changes), adapter name/index/LUID, free memory,
/// OS UBR. When the evaluated backend is CUDA only NVIDIA adapters are included, so a hybrid
/// iGPU appearing/disappearing does not change a CUDA fingerprint; Vulkan cannot be attributed to
/// one adapter in advance, so it keeps every hardware adapter.
/// </summary>
internal static class EvaluationHardwareFingerprint
{
    internal const string CurrentPrefix = "hw2-sha256:";
    internal const string LegacyPrefix = "dxgi-sha256:";
    private const uint NvidiaVendorId = 0x10de;

    internal static bool IsCurrentVersion(string? fingerprint) =>
        fingerprint is { Length: > 0 } && fingerprint.StartsWith(CurrentPrefix, StringComparison.Ordinal);

    internal static bool IsLegacyVersion(string? fingerprint) =>
        fingerprint is { Length: > 0 } && fingerprint.StartsWith(LegacyPrefix, StringComparison.Ordinal);

    /// <summary>Point-in-time observation for an explicit shortlist, separate from persisted hw2.
    /// Positively observed adapter instances must agree throughout one review. Order uses the
    /// eligible DXGI observations, not the list's transport order or an unrelated CUDA iGPU.</summary>
    internal static EvaluationHardwareAttestation BuildForShortlist(
        GpuInventoryStatus? inventory, HostEvaluationFacts facts, string backend, bool requireDxgi)
    {
        EvaluationHardwareAttestation durable = Build(inventory, facts, backend);
        if (!durable.Complete) return durable;
        if (inventory?.Source != "dxgi")
            return requireDxgi ? WithoutObservation(durable) : durable;
        bool cudaScope = string.Equals(backend, "text-cuda", StringComparison.OrdinalIgnoreCase);
        GpuAdapterStatus[] adapters = inventory.Adapters
            .Where(item => !item.IsSoftware && (!cudaScope || item.VendorId == NvidiaVendorId))
            .OrderBy(item => item.Index).ToArray();
        if (adapters.Length == 0 || adapters.Any(item => item.DxgiLuid is null or 0 || item.Index < 0)
            || adapters.DistinctBy(item => item.DxgiLuid).Count() != adapters.Length
            || adapters.DistinctBy(item => item.Index).Count() != adapters.Length)
            return WithoutObservation(durable);
        string scope = string.Join(",", adapters.Select(item => string.Create(CultureInfo.InvariantCulture,
            $"{item.DxgiLuid!.Value:x16}:{item.VendorId:x4}:{item.DeviceId:x4}")));
        return durable with { AdapterObservation = scope };

        static EvaluationHardwareAttestation WithoutObservation(EvaluationHardwareAttestation evidence) =>
            evidence with { Complete = false, Unavailable = ["gpu-adapter-observation"] };
    }

    internal static EvaluationHardwareAttestation Build(GpuInventoryStatus? inventory, HostEvaluationFacts facts,
        string? backend = null)
    {
        bool cudaScope = string.Equals(backend, "text-cuda", StringComparison.OrdinalIgnoreCase);
        var missing = new List<string>();
        var adapterTokens = new List<string>();

        if (inventory is not { Available: true })
        {
            missing.Add("gpu-inventory");
        }
        else
        {
            GpuAdapterStatus[] hardware = inventory.Adapters
                .Where(a => !a.IsSoftware && (!cudaScope || a.VendorId == NvidiaVendorId)).ToArray();
            if (hardware.Length == 0) missing.Add("gpu-adapter");
            foreach (GpuAdapterStatus a in hardware)
            {
                string driver = string.IsNullOrWhiteSpace(a.DriverVersion) ? "unavailable" : a.DriverVersion.Trim();
                if (driver == "unavailable") missing.Add($"gpu-driver:{a.VendorId:x4}:{a.DeviceId:x4}");
                adapterTokens.Add(string.Create(CultureInfo.InvariantCulture,
                    $"{a.VendorId:x4}:{a.DeviceId:x4}:{a.DedicatedVideoMemoryBytes}:{driver}"));
            }
        }
        // Adapter enumeration order is not stable identity.
        adapterTokens.Sort(StringComparer.Ordinal);

        string cpu = string.IsNullOrWhiteSpace(facts.CpuIdentifier) ? "unavailable" : facts.CpuIdentifier.Trim();
        if (cpu == "unavailable") missing.Add("cpu");
        if (facts.LogicalProcessors <= 0) missing.Add("cpu-threads");
        string os = string.IsNullOrWhiteSpace(facts.OsBuild) ? "unavailable" : facts.OsBuild.Trim();
        if (os == "unavailable") missing.Add("os-build");

        string canonical = string.Join("|", "hw2",
            "scope=" + (cudaScope ? "cuda-nvidia" : "all-hardware"),
            "gpu=" + string.Join(";", adapterTokens),
            "cpu=" + cpu,
            "threads=" + Math.Max(0, facts.LogicalProcessors).ToString(CultureInfo.InvariantCulture),
            "os=" + os);
        string fingerprint = CurrentPrefix + Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(canonical))).ToLowerInvariant();
        return new EvaluationHardwareAttestation(fingerprint, missing.Count == 0, missing);
    }
}

/// <summary>
/// Runtime-dependency identity (v2): the launcher executable hash is supplied by the caller; this
/// adds the full SHA-256 of every sibling native library, so a swapped ggml/CUDA/Vulkan/cuBLAS DLL
/// next to an unchanged llama-server.exe changes the fingerprint (sizes alone can collide). GGUF
/// model files are never read here. Hashes are cached in-process only when the file's identity
/// (volume serial + file index + size + last-write + NTFS change time) is fully known and
/// unchanged; timestamps alone are not trusted, so any identity read failure means rehash.
/// </summary>
internal static class RuntimeDependencyFingerprint
{
    internal const string Prefix = "rtv2-sha256:";
    private const int MaxFiles = 512;
    private const int MaxDirectoryEntries = 8192;
    private const FileAttributes NonLocalAttributes = FileAttributes.ReparsePoint | FileAttributes.Offline | FileAttributes.Device
        | (FileAttributes)0x00440000; // Recall-on-open / recall-on-data-access placeholders.

    private static readonly string[] Extensions = { ".dll", ".so", ".dylib", ".exe", ".spv" };
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> Cache = new();

    internal static Task<string> ComputeAsync(string directory, string executableSha256Hex,
        CancellationToken cancellationToken) =>
        HashManifestAsync(directory, executableSha256Hex, null, cancellationToken);

    internal static Task<string> ComputeWithExecutableAsync(string directory, string executable,
        CancellationToken cancellationToken) =>
        HashManifestAsync(directory, null, Path.GetFullPath(executable), cancellationToken);

    private static async Task<string> HashManifestAsync(string directory, string? executableSha256Hex,
        string? executablePath, CancellationToken cancellationToken)
    {
        FileInfo[] files = ReadManifestInventory(directory, cancellationToken);
        if (executablePath is not null &&
            !files.Any(file => string.Equals(file.FullName, executablePath, StringComparison.OrdinalIgnoreCase)))
            throw InvalidManifest();
        var lines = new List<string>(files.Length);
        foreach (FileInfo f in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            f.Refresh();
            if ((f.Attributes & (NonLocalAttributes | FileAttributes.Directory)) != 0)
                throw InvalidManifest();
            await using var s = new FileStream(f.FullName, FileMode.Open, FileAccess.Read,
                FileShare.Read, 1024 * 1024, useAsync: true);
            long length = s.Length;
            string? key = TryIdentityKey(s);
            if (key is null || !Cache.TryGetValue(key, out string? hash))
            {
                hash = Convert.ToHexString(await SHA256.HashDataAsync(s, cancellationToken)
                    .ConfigureAwait(false)).ToLowerInvariant();
                if (key is not null)
                {
                    // A known changed handle is neither comparable nor safe to cache.
                    if (TryIdentityKey(s) != key) throw InvalidManifest();
                    if (Cache.Count > 4096) Cache.Clear();
                    Cache[key] = hash;
                }
            }
            if (s.Length != length) throw InvalidManifest();
            if (executablePath is not null && string.Equals(f.FullName, executablePath, StringComparison.OrdinalIgnoreCase))
                executableSha256Hex = hash; // One observed executable digest, not a second file read.
            lines.Add(f.Name.ToLowerInvariant() + ":" + length.ToString(CultureInfo.InvariantCulture) + ":" + hash);
        }
        // A newly added/removed pathname during the bounded observation cannot look like the
        // earlier exact cohort. Equal samples are not a native file/launch lease.
        FileInfo[] after = ReadManifestInventory(directory, cancellationToken);
        if (!files.Select(f => f.Name).SequenceEqual(after.Select(f => f.Name), StringComparer.Ordinal))
            throw InvalidManifest();
        if (executableSha256Hex is null) throw InvalidManifest();
        string manifest = "exe=" + executableSha256Hex + "|" + string.Join(";", lines);
        return Prefix + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(manifest))).ToLowerInvariant();
    }

    private static FileInfo[] ReadManifestInventory(string directory, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var root = new DirectoryInfo(directory);
        var ancestry = new Stack<string>();
        for (DirectoryInfo? ancestor = root; ancestor is not null; ancestor = ancestor.Parent)
            ancestry.Push(ancestor.FullName);
        // Inspect ancestors first. An ordinary-looking runtime under a junction or
        // symlink is not a verified local inventory. This is not a path lease.
        while (ancestry.TryPop(out string? path))
        {
            cancellationToken.ThrowIfCancellationRequested();
            FileAttributes attributes = File.GetAttributes(path);
            if ((attributes & NonLocalAttributes) != 0 || (attributes & FileAttributes.Directory) == 0)
                throw InvalidManifest();
        }
        var files = new List<FileInfo>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int visited = 0;
        foreach (FileSystemInfo item in root.EnumerateFileSystemInfos("*", SearchOption.TopDirectoryOnly))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (++visited > MaxDirectoryEntries) throw InvalidManifest();
            if (item is not FileInfo file || !Extensions.Contains(file.Extension, StringComparer.OrdinalIgnoreCase)) continue;
            // Do not truncate at MaxFiles. One unverified eligible sibling would permit
            // an incomplete runtime's byte digest to match an older measured environment.
            if (files.Count == MaxFiles || !names.Add(file.Name)
                || (file.Attributes & (NonLocalAttributes | FileAttributes.Directory)) != 0)
                throw InvalidManifest();
            files.Add(file);
        }
        files.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name));
        return files.ToArray();
    }

    private static InvalidDataException InvalidManifest() =>
        new("The runtime dependency inventory is incomplete or ambiguous.");

    /// <summary>Volume serial + file index + size + last-write + change time, or null if any is unreadable.</summary>
    private static string? TryIdentityKey(FileStream stream)
    {
        try
        {
            if (!OperatingSystem.IsWindows()) return null;
            SafeFileHandle handle = stream.SafeFileHandle;
            if (!GetFileInformationByHandle(handle, out BY_HANDLE_FILE_INFORMATION info)) return null;
            if (!GetFileInformationByHandleEx(handle, 0 /* FileBasicInfo */, out FILE_BASIC_INFO basic,
                    (uint)Marshal.SizeOf<FILE_BASIC_INFO>())) return null;
            if (basic.ChangeTime == 0) return null;
            // Racy-timestamp guard (as in Git's index): a file written or changed within the last
            // few seconds can be rewritten again inside the same filesystem timestamp tick with
            // identical size, so its identity would not change. Such a file is never cached.
            long newest = Math.Max(basic.LastWriteTime, basic.ChangeTime);
            if (newest > DateTime.UtcNow.ToFileTimeUtc() - 3 * TimeSpan.TicksPerSecond) return null;
            long size = ((long)info.FileSizeHigh << 32) | info.FileSizeLow;
            return string.Create(CultureInfo.InvariantCulture,
                $"{info.VolumeSerialNumber:x}:{info.FileIndexHigh:x8}:{info.FileIndexLow:x8}:{size}:{basic.LastWriteTime}:{basic.ChangeTime}");
        }
        catch { return null; }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BY_HANDLE_FILE_INFORMATION
    {
        public uint FileAttributes;
        public uint CreationLow, CreationHigh, AccessLow, AccessHigh, WriteLow, WriteHigh;
        public uint VolumeSerialNumber, FileSizeHigh, FileSizeLow, NumberOfLinks, FileIndexHigh, FileIndexLow;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FILE_BASIC_INFO
    {
        public long CreationTime, LastAccessTime, LastWriteTime, ChangeTime;
        public uint FileAttributes;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out BY_HANDLE_FILE_INFORMATION info);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int infoClass,
        out FILE_BASIC_INFO info, uint size);
}
