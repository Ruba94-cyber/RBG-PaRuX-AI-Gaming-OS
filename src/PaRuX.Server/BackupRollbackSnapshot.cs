using System.Security.Cryptography;
using PaRuX.Contracts;

namespace PaRuX.Server;

/// <summary>In-memory evidence from this restore's exact private snapshot writer; not a portable backup signature.</summary>
internal sealed record BackupRollbackSnapshot(long CompressedLength, string Sha256)
{
    internal async Task<FileStream> OpenVerifiedAsync(string path, bool requireOrdinaryDirectory, CancellationToken ct)
    {
        const string unconfirmed = "The original safety snapshot could not be verified.";
        ct.ThrowIfCancellationRequested();
        if (CompressedLength <= 0 || CompressedLength > BackupTransferLimits.MaximumCompressedImportBytes
            || !Path.IsPathFullyQualified(path)
            || (requireOrdinaryDirectory && CorporatePackagePathObservation.InspectDirectoryChain(Path.GetDirectoryName(path)!)
                != DirectoryObservation.Ordinary)
            || (File.GetAttributes(path) & (FileAttributes.Directory | CorporatePackagePathObservation.UnavailableLocalPath)) != 0)
            throw new InvalidDataException(unconfirmed);

        // Verify, rewind and retain one handle. In Windows this sharing mode
        // does not allow existing or subsequent write/delete handles.
        var held = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.Asynchronous);
        try
        {
            if (held.Length != CompressedLength) throw new InvalidDataException(unconfirmed);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[64 * 1024];
            for (long remaining = CompressedLength; remaining > 0;)
            {
                int read = await held.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, remaining)), ct).ConfigureAwait(false);
                if (read == 0) throw new InvalidDataException(unconfirmed);
                hash.AppendData(buffer, 0, read);
                remaining -= read;
            }
            if (await held.ReadAsync(buffer.AsMemory(0, 1), ct).ConfigureAwait(false) != 0
                || held.Length != CompressedLength
                || !string.Equals(Convert.ToHexStringLower(hash.GetHashAndReset()), Sha256, StringComparison.Ordinal))
                throw new InvalidDataException(unconfirmed);
            ct.ThrowIfCancellationRequested();
            held.Position = 0;
            return held;
        }
        catch
        {
            await held.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }
}
