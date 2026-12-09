using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace PaRuX.Server;

/// <summary>Read-only verification of publisher-bound assets already on disk. This type never downloads files.</summary>
internal static class PinnedLocalMediaSnapshot
{
    internal sealed record Entry(string FileName, long Bytes, string PublisherHash, bool Lfs);
    internal const string IdentityMismatch = "A local media snapshot input does not match the pinned identity.";

    internal static bool MatchesReadyMarker(string path, IReadOnlyDictionary<string, string> expected)
    {
        if (!File.Exists(path) || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            return false;
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        return MatchesReadyMarker(stream, expected);
    }

    internal static bool MatchesReadyMarker(Stream stream, IReadOnlyDictionary<string, string> expected)
    {
        if (expected.Count == 0) return false;
        const int maxBytes = 4096;
        byte[] record = new byte[maxBytes + 1];
        int length = stream.ReadAtLeast(record, record.Length, throwOnEndOfStream: false);
        if (length == 0 || length > maxBytes) return false;
        try
        {
            using JsonDocument document = JsonDocument.Parse(record.AsMemory(0, length));
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;

            var seen = new HashSet<string>(StringComparer.Ordinal);
            int matched = 0;
            foreach (JsonProperty property in root.EnumerateObject())
            {
                if (!seen.Add(property.Name)) return false;
                if (!expected.TryGetValue(property.Name, out string? pin)) continue;
                if (property.Value.ValueKind != JsonValueKind.String
                    || !string.Equals(property.Value.GetString(), pin, StringComparison.Ordinal)) return false;
                matched++;
            }

            return matched == expected.Count;
        }
        catch (JsonException) { return false; }
    }

    internal static bool HasExpectedLengths(string root, IReadOnlyList<Entry> entries)
    {
        try
        {
            ValidateLayout(root, entries);
            return true;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static void ValidateLayout(string root, IReadOnlyList<Entry> entries)
    {
        var map = new Dictionary<string, Dictionary<string, Entry?>>(StringComparer.Ordinal)
        {
            [""] = new(StringComparer.Ordinal)
        };
        foreach (Entry entry in entries)
        {
            string[] segments = entry.FileName.Split('/');
            if (segments.Length is < 1 or > 2 || segments.Any(part => part is "." or ".." or ".cache"
                || part.Length is < 1 or > 128 || part.EndsWith('.')
                || !part.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '.' or '_' or '-')))
                throw new InvalidDataException("A pinned media path is not a supported local relative path.");
            if (segments.Length == 1) map[""].Add(segments[0], entry);
            else
            {
                if (!map.TryGetValue(segments[0], out Dictionary<string, Entry?>? nested))
                {
                    map[""].Add(segments[0], null);
                    nested = new(StringComparer.Ordinal);
                    map.Add(segments[0], nested);
                }
                nested.Add(segments[1], entry);
            }
        }

        foreach ((string folder, Dictionary<string, Entry?> expected) in map)
        {
            var dir = new DirectoryInfo(folder.Length == 0 ? root : Path.Combine(root, folder));
            if (!dir.Exists || (dir.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("The pinned media snapshot directory is missing or linked.");

            int matched = 0;
            foreach (FileSystemInfo item in dir.EnumerateFileSystemInfos())
            {
                // Older Hub setup may have left non-input bookkeeping in the root.
                if (folder.Length == 0 && item.Name == ".cache" && item is DirectoryInfo
                    && (item.Attributes & FileAttributes.ReparsePoint) == 0) continue;
                if (!expected.TryGetValue(item.Name, out Entry? entry)
                    || (item.Attributes & FileAttributes.ReparsePoint) != 0
                    || (entry == null ? item is not DirectoryInfo
                        : item is not FileInfo file || file.Length != entry.Bytes))
                    throw new InvalidDataException("The pinned media snapshot contains an unexpected, linked or resized input.");
                matched++;
            }
            if (matched != expected.Count)
                throw new InvalidDataException("The pinned media snapshot is incomplete.");
        }
    }

    // Hold each verified file through loading/use. Windows file sharing prevents
    // normal write/delete opens while a worker holds these handles. This is not a
    // security boundary against a privileged process or an untrusted runtime.
    internal static async Task<IDisposable> OpenVerifiedAsync(
        string root, IReadOnlyList<Entry> entries, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ValidateLayout(root, entries);
        var lease = new SnapshotLease();
        try
        {
            foreach (Entry entry in entries.OrderBy(entry => entry.Lfs))
            {
                ct.ThrowIfCancellationRequested();
                var stream = new FileStream(
                    Path.Combine(root, entry.FileName), FileMode.Open, FileAccess.Read, FileShare.Read,
                    bufferSize: 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
                lease.Files.Add(stream);
                if (stream.Length != entry.Bytes
                    || !await MatchesPublisherIdentityAsync(stream, entry, ct).ConfigureAwait(false))
                    throw new InvalidDataException(IdentityMismatch);
            }
            ValidateLayout(root, entries);
            ct.ThrowIfCancellationRequested();
            return lease;
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    private sealed class SnapshotLease : IDisposable
    {
        internal List<FileStream> Files { get; } = new();

        public void Dispose()
        {
            foreach (FileStream stream in Files) stream.Dispose();
            Files.Clear();
        }
    }

    internal static async Task<bool> MatchesPublisherIdentityAsync(Stream source, Entry entry, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (entry.Bytes <= 0) return false;
        // Local Git-blob compatibility only. The exact SHA-256 for the LFS weight
        // is required separately; the public install path does not retrieve blobs.
        using var hash = IncrementalHash.CreateHash(entry.Lfs ? HashAlgorithmName.SHA256 : HashAlgorithmName.SHA1);
        if (!entry.Lfs)
            hash.AppendData(Encoding.ASCII.GetBytes("blob " + entry.Bytes.ToString(CultureInfo.InvariantCulture) + "\0"));
        long remaining = entry.Bytes;
        byte[] buffer = new byte[128 * 1024];
        while (remaining > 0)
        {
            int read = await source.ReadAsync(buffer.AsMemory(0, (int)Math.Min(remaining, buffer.Length)), ct)
                .ConfigureAwait(false);
            if (read == 0) return false;
            remaining -= read;
            hash.AppendData(buffer, 0, read);
        }
        if (await source.ReadAsync(buffer.AsMemory(0, 1), ct).ConfigureAwait(false) != 0) return false;
        return string.Equals(Convert.ToHexString(hash.GetHashAndReset()), entry.PublisherHash, StringComparison.OrdinalIgnoreCase);
    }
}
