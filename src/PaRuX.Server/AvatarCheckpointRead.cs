using System.Security.Cryptography;

namespace PaRuX.Server;

/// <summary>Open a pinned managed checkpoint for reading and hold that same read handle until
/// the caller is done. A regular file and matching length alone are not authorization to load it.</summary>
internal static class AvatarCheckpointRead
{
    internal static async Task<FileStream> OpenVerifiedAsync(
        string path, long expectedBytes, string expectedSha256, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (expectedBytes <= 0 || !VerifiedDownload.IsValidSha256(expectedSha256))
            throw new InvalidDataException("A managed avatar checkpoint requires a pinned length and SHA-256.");

        string filename = Path.GetFileName(path);
        if (!File.Exists(path))
            throw new InvalidDataException("The pinned avatar checkpoint is missing: " + filename + ".");
        const FileAttributes unsupported = FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Offline
            | (FileAttributes)0x40000 | (FileAttributes)0x400000;
        string? parent = Path.GetDirectoryName(Path.GetFullPath(path));
        if ((File.GetAttributes(path) & unsupported) != 0 || parent is null
            || (File.GetAttributes(parent) & (unsupported & ~FileAttributes.Directory)) != 0)
            throw new InvalidDataException("The managed avatar checkpoint is not a regular local file: " + filename + ".");

        var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            1 << 20, FileOptions.Asynchronous | FileOptions.SequentialScan);
        try
        {
            if (input.Length != expectedBytes)
                throw InvalidBytes(filename);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            byte[] buffer = new byte[(int)Math.Min(expectedBytes, 1 << 20)];
            long remaining = expectedBytes;
            while (remaining > 0)
            {
                int count = await input.ReadAsync(buffer.AsMemory(0, (int)Math.Min(remaining, buffer.Length)), ct)
                    .ConfigureAwait(false);
                if (count == 0) throw InvalidBytes(filename);
                hash.AppendData(buffer, 0, count);
                remaining -= count;
            }
            if (await input.ReadAsync(buffer.AsMemory(0, 1), ct).ConfigureAwait(false) != 0
                || input.Length != expectedBytes
                || !CryptographicOperations.FixedTimeEquals(hash.GetHashAndReset(), Convert.FromHexString(expectedSha256)))
                throw InvalidBytes(filename);
            ct.ThrowIfCancellationRequested();
            input.Position = 0;
            return input;
        }
        catch
        {
            await input.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static InvalidDataException InvalidBytes(string filename) =>
        new("The cached avatar checkpoint does not match its pin: " + filename + ". The existing file was not changed.");
}
