using System.Collections.Concurrent;
using System.Text;
using System.Text.RegularExpressions;
using PaRuX.Contracts;

namespace PaRuX.Server;

public enum RuntimeArchitectureSupport
{
    /// <summary>The installed runtime binaries contain this GGUF architecture name.</summary>
    Listed,
    /// <summary>Runtime binaries were scanned and the architecture name is absent: the runtime cannot load this model family.</summary>
    NotListed,
    /// <summary>No runtime folder, no usable architecture name, or nothing scannable. Never treated as a verdict.</summary>
    Unknown
}

/// <summary>
/// Dynamic "can this installed llama.cpp load that model family?" evidence. llama.cpp keeps every architecture it can load as a
/// name string inside <c>llama.dll</c> (LLM_ARCH_NAMES), so the installed build itself answers the question for any model that
/// appears tomorrow, with no hand-maintained version table. Presence is strong but not complete proof (a family can be listed
/// and still need a newer feature); absence is a reliable refusal. A real load/evaluation remains the final authority.
/// The scan reads the runtime's own files only, never executes them, and caches per file identity.
/// </summary>
public static class LlamaRuntimeArchitectureSupport
{
    private static readonly Regex ValidName = new(@"^[a-z0-9][a-z0-9._-]{1,63}$", RegexOptions.CultureInvariant);
    private static readonly ConcurrentDictionary<string, bool> Cache = new();
    private const int ChunkBytes = 4 * 1024 * 1024;
    private const long MinimumBinaryBytes = 64 * 1024;

    public static RuntimeArchitectureSupport Check(string? runtimeDirectory, string? architecture)
    {
        if (string.IsNullOrWhiteSpace(runtimeDirectory) || string.IsNullOrWhiteSpace(architecture)) return RuntimeArchitectureSupport.Unknown;
        string name = architecture.Trim().ToLowerInvariant();
        if (!ValidName.IsMatch(name)) return RuntimeArchitectureSupport.Unknown;
        string directory;
        try
        {
            directory = File.Exists(runtimeDirectory) ? Path.GetDirectoryName(Path.GetFullPath(runtimeDirectory))! : Path.GetFullPath(runtimeDirectory);
            if (!Directory.Exists(directory)) return RuntimeArchitectureSupport.Unknown;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or IOException) { return RuntimeArchitectureSupport.Unknown; }

        bool scanned = false, incomplete = false;
        foreach (string file in CandidateFiles(directory))
        {
            bool? found = ObserveName(file, name);
            if (found is null) { incomplete = true; continue; }
            scanned = true;
            if (found == true) return RuntimeArchitectureSupport.Listed;
        }
        return scanned && !incomplete ? RuntimeArchitectureSupport.NotListed : RuntimeArchitectureSupport.Unknown;
    }

    internal static bool IsCanonicalArchitecture(string? architecture) =>
        architecture is not null && architecture == architecture.Trim() && ValidName.IsMatch(architecture);

    // Only the canonical core file beside this exact configured executable can
    // provide package-level evidence for a starter. This is not child load proof.
    internal static RuntimeArchitectureSupport ObserveCanonicalStarterPackage(string? executable, string? architecture,
        Func<string, FileAttributes>? readAttributes = null)
    {
        readAttributes ??= File.GetAttributes;
        if (string.IsNullOrWhiteSpace(executable) || string.IsNullOrWhiteSpace(architecture)) return RuntimeArchitectureSupport.Unknown;
        string name = architecture.Trim().ToLowerInvariant();
        if (!IsCanonicalArchitecture(name)) return RuntimeArchitectureSupport.Unknown;
        try
        {
            executable = CorporateModelImportPolicy.GetApprovedLocalPath(executable);
            if (executable is null
                || !string.Equals(Path.GetFileName(executable), "llama-server.exe", StringComparison.OrdinalIgnoreCase))
                return RuntimeArchitectureSupport.Unknown;
            string directory = Path.GetDirectoryName(executable)!;
            string core = Path.Combine(directory, "llama.dll");
            const FileAttributes nonOrdinary = CorporatePackagePathObservation.UnavailableLocalPath | FileAttributes.Directory;
            bool IsOrdinaryPackage() =>
                CorporatePackagePathObservation.InspectDirectoryChain(directory, readAttributes) == DirectoryObservation.Ordinary
                && (readAttributes(executable) & nonOrdinary) == 0
                && (readAttributes(core) & nonOrdinary) == 0;
            if (!IsOrdinaryPackage()) return RuntimeArchitectureSupport.Unknown;
            var file = new FileInfo(core);
            if (file.Length is < MinimumBinaryBytes or > 256 * 1024 * 1024) return RuntimeArchitectureSupport.Unknown;
            string? executableIdentity = Identity(executable);
            if (executableIdentity is null) return RuntimeArchitectureSupport.Unknown;
            bool? listed = ObserveName(core, name);
            if (!IsOrdinaryPackage() || Identity(executable) != executableIdentity) return RuntimeArchitectureSupport.Unknown;
            return listed switch
            {
                true => RuntimeArchitectureSupport.Listed,
                false => RuntimeArchitectureSupport.NotListed,
                null => RuntimeArchitectureSupport.Unknown
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        { return RuntimeArchitectureSupport.Unknown; }
    }

    private static bool? ObserveName(string path, string name)
    {
        string? identity = Identity(path);
        if (identity is null) return null;
        string key = identity + "|" + name;
        if (Cache.TryGetValue(key, out bool cached)) return Identity(path) == identity ? cached : null;
        bool? observed = ContainsName(path, name);
        // Failed reads cannot rule out support and must not poison later observations.
        if (observed is not bool complete || Identity(path) != identity) return null;
        Cache.TryAdd(key, complete);
        return complete;
    }

    public static void InvalidateCache() => Cache.Clear();

    private static IEnumerable<string> CandidateFiles(string directory)
    {
        var files = new List<string>();
        try
        {
            foreach (string pattern in new[] { "llama*.dll", "libllama*.so*", "libllama*.dylib", "llama-server.exe", "llama-server" })
                files.AddRange(Directory.EnumerateFiles(directory, pattern, SearchOption.TopDirectoryOnly));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return files.Distinct(StringComparer.OrdinalIgnoreCase).Where(f => { try { return new FileInfo(f).Length >= MinimumBinaryBytes; } catch { return false; } });
    }

    private static string? Identity(string file)
    {
        try
        {
            var info = new FileInfo(file);
            return info.Exists ? info.FullName.ToLowerInvariant() + "|" + info.Length + "|" + info.LastWriteTimeUtc.Ticks : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private static bool IsNameByte(byte b) => b is >= (byte)'a' and <= (byte)'z' or >= (byte)'0' and <= (byte)'9' or (byte)'.' or (byte)'_' or (byte)'-';

    /// <summary>True when the exact name occurs as a whole token (not as part of a longer name such as "qwen4exp2").</summary>
    internal static bool? ContainsName(string file, string name)
    {
        byte[] needle = Encoding.ASCII.GetBytes(name);
        try
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16, FileOptions.SequentialScan);
            return ContainsName(stream, needle);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    internal static bool? ContainsHeldStarterFamily(FileStream stream, string architecture, Func<int, bool> admitRead)
    {
        stream.Position = 0;
        return ContainsName(stream, Encoding.ASCII.GetBytes(architecture), admitRead, standalone: true);
    }

    private static bool? ContainsName(Stream stream, byte[] needle, Func<int, bool>? admitRead = null, bool standalone = false)
    {
        const int bufferExtras = 2;
        byte[] buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(ChunkBytes + needle.Length + bufferExtras);
        try
        {
            int carry = 0;
            while (true)
            {
                int count = admitRead is null ? ChunkBytes : (int)Math.Min(ChunkBytes, stream.Length - stream.Position);
                if (count < 0 || admitRead?.Invoke(count) == false) return null;
                int read = stream.Read(buffer, carry, count);
                if (read <= 0) return false;
                int length = carry + read;
                ReadOnlySpan<byte> span = buffer.AsSpan(0, length);
                int from = 0;
                while (from <= length - needle.Length)
                {
                    int index = span[from..].IndexOf(needle);
                    if (index < 0) break;
                    int at = from + index;
                    bool leftOk = standalone ? at > 0 && buffer[at - 1] == 0 : at == 0 || !IsNameByte(buffer[at - 1]);
                    bool rightOk = standalone ? at + needle.Length < length && buffer[at + needle.Length] == 0
                        : at + needle.Length >= length || !IsNameByte(buffer[at + needle.Length]);
                    // At a chunk edge the neighbour byte may not be loaded yet: re-examine it with the next chunk.
                    if (at + needle.Length >= length && read == ChunkBytes) break;
                    if (leftOk && rightOk) return true;
                    from = at + 1;
                }
                // Keep a tail so a name that straddles two chunks is seen whole.
                int keep = Math.Min(length, needle.Length + 1);
                Buffer.BlockCopy(buffer, length - keep, buffer, 0, keep);
                carry = keep;
            }
        }
        finally { System.Buffers.ArrayPool<byte>.Shared.Return(buffer); }
    }
}
