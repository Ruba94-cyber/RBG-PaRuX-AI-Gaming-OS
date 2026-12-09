using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace PaRuX.Server;

/// <summary>
/// The semantic judge is a fixed evaluation fixture, not a model recommendation.
/// This validator never fetches anything. LFS weights use the publisher SHA-256;
/// metadata bytes already present locally are checked against their pinned Git blob
/// identities. Git blob identifiers are never a substitute for a download SHA-256.
/// </summary>
internal static class ClipJudgeLocalSnapshot
{
    internal sealed record Entry(string FileName, long Bytes, string PublisherHash, bool Lfs);
    internal static readonly IReadOnlyList<Entry> Entries = Array.AsReadOnly(new[]
    {
        new Entry("config.json", 4186, "a2a88b96561196777ca173b15309ea859f4d2ce0", false),
        new Entry("merges.txt", 524657, "bbfec752c9a675946c6dce106def6f35c882dcc2", false),
        new Entry("model.safetensors", 605157884, "99d28a652e6ec46629ab7047a0ac82c69b1fe11e0ce672c43af65d3a9a3fc05d", true),
        new Entry("preprocessor_config.json", 316, "5a12a1eb250987a4eee0e3e7d7338c4b22724be1", false),
        new Entry("special_tokens_map.json", 389, "9bfb42aa97dcd61e89f279ccaee988bccb4fabae", false),
        new Entry("tokenizer.json", 2224041, "564c0ebd5ce29c4ee4864004aee693deadd3128c", false),
        new Entry("tokenizer_config.json", 592, "4fdaf6842dd5a725b940c92b6b692490ce59d548", false),
        new Entry("vocab.json", 862328, "182766ce89b439768edadda342519f33802f5364", false)
    });

    internal const string AssetPolicy = "existing-pinned-local-v1";

    internal static bool HasExpectedLengths(string root)
    {
        try
        {
            ValidateLayout(root, Entries);
            return true;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static void ValidateLayout(string root, IReadOnlyList<Entry> entries)
    {
        var dir = new DirectoryInfo(root);
        if (!dir.Exists || (dir.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("The local CLIP snapshot directory is missing or linked.");

        var expected = entries.ToDictionary(entry => entry.FileName, StringComparer.Ordinal);
        int matched = 0;
        foreach (FileSystemInfo item in dir.EnumerateFileSystemInfos())
        {
            // Previous Hugging Face setup may have left non-input bookkeeping here.
            if (item.Name == ".cache" && item is DirectoryInfo
                && (item.Attributes & FileAttributes.ReparsePoint) == 0) continue;
            if (item is not FileInfo file || !expected.TryGetValue(item.Name, out Entry? entry)
                || (file.Attributes & FileAttributes.ReparsePoint) != 0 || file.Length != entry.Bytes)
                throw new InvalidDataException("The local CLIP snapshot contains an unexpected, linked or resized input.");
            matched++;
        }
        if (matched != entries.Count)
            throw new InvalidDataException("The local CLIP snapshot is incomplete.");
    }

    // Hold each verified file through loading/use. Windows file sharing prevents
    // normal write/delete opens while a worker holds these handles. This is not a
    // security boundary against a privileged process or an untrusted runtime.
    internal static async Task<IDisposable> OpenVerifiedAsync(
        string root, CancellationToken ct, IReadOnlyList<Entry>? entries = null)
    {
        entries ??= Entries;
        ct.ThrowIfCancellationRequested();
        ValidateLayout(root, entries);
        var lease = new SnapshotLease();
        try
        {
            foreach (Entry entry in entries)
            {
                ct.ThrowIfCancellationRequested();
                var stream = new FileStream(
                    Path.Combine(root, entry.FileName), FileMode.Open, FileAccess.Read, FileShare.Read,
                    bufferSize: 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
                lease.Files.Add(stream);
                if (stream.Length != entry.Bytes
                    || !await MatchesPublisherIdentityAsync(stream, entry, ct).ConfigureAwait(false))
                    throw new InvalidDataException("A local CLIP snapshot input does not match the pinned identity.");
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
