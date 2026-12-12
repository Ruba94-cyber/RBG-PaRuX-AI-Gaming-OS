using System.Collections.Concurrent;
using System.Text;
using System.Text.RegularExpressions;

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
            string? identity = Identity(file);
            if (identity is null) { incomplete = true; continue; }
            string cacheKey = identity + "|" + name;
            if (!Cache.TryGetValue(cacheKey, out bool found))
            {
                bool? observed = ContainsName(file, name);
                // Failed reads cannot rule out support and must not poison
                // the memo for the same binary after access is restored.
                if (observed is not bool complete || Identity(file) != identity)
                {
                    incomplete = true;
                    continue;
                }
                found = complete;
                Cache.TryAdd(cacheKey, found);
            }
            scanned = true;
            if (found) return RuntimeArchitectureSupport.Listed;
        }
        return scanned && !incomplete ? RuntimeArchitectureSupport.NotListed : RuntimeArchitectureSupport.Unknown;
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
            var buffer = new byte[ChunkBytes + needle.Length + 2];
            int carry = 0;
            while (true)
            {
                int read = stream.Read(buffer, carry, ChunkBytes);
                if (read <= 0) return false;
                int length = carry + read;
                ReadOnlySpan<byte> span = buffer.AsSpan(0, length);
                int from = 0;
                while (from <= length - needle.Length)
                {
                    int index = span[from..].IndexOf(needle);
                    if (index < 0) break;
                    int at = from + index;
                    bool leftOk = at == 0 || !IsNameByte(buffer[at - 1]);
                    bool rightOk = at + needle.Length >= length || !IsNameByte(buffer[at + needle.Length]);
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
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }
}
