using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Contracts;

namespace PaRuX.Services;

/// <summary>Keeps the selected Windows file open without write or delete sharing across
/// confirmation, transfer, and any separately confirmed incomplete-snapshot retry.</summary>
internal sealed class BackupRestoreUpload : IDisposable
{
    private readonly FileStream _file;
    private readonly long _length;
    private int _writing;

    private BackupRestoreUpload(FileStream file)
    {
        _file = file;
        _length = file.Length;
        if (_length <= 0 || _length > BackupTransferLimits.MaximumCompressedImportBytes)
            throw new InvalidDataException("Choose a nonempty backup ZIP no larger than 8 GiB.");
    }

    internal static BackupRestoreUpload Open(string path)
    {
        if (!Path.IsPathFullyQualified(path))
            throw new InvalidDataException("Choose a backup ZIP available as a local file.");
        var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        try { return new BackupRestoreUpload(file); }
        catch { file.Dispose(); throw; }
    }

    internal HttpContent CreateContent() => new UploadContent(this, null);

    internal HttpContent CreateReviewedContent(string digest) => new UploadContent(this, digest);

    internal async Task<string> ReadDigestAsync(CancellationToken ct) =>
        (await ReviewAsync(ct, inspect: false).ConfigureAwait(false)).Digest
        ?? throw new InvalidDataException("The selected backup digest is unavailable.");

    internal async Task<(string? Digest, BackupArchiveReview.Summary? Contents)> ReviewAsync(
        CancellationToken ct, bool inspect = true)
    {
        ct.ThrowIfCancellationRequested();
        if (Interlocked.CompareExchange(ref _writing, 1, 0) != 0)
            throw new IOException("The backup file is already being read.");
        try
        {
            if (_file.Length != _length) throw new IOException("The selected backup length changed.");
            // The context-free worker reads only from the same existing file lease.
            // A metadata-only preview is not an excuse to inspect remote locations.
            BackupArchiveReview.Observation observation = inspect && OperatingSystem.IsWindows()
                ? await Task.Run(() => BackupArchiveReview.InspectVerifiedWindowsSelection(_file, _file.Name,
                    root => new DriveInfo(root).DriveType,
                    parent => CorporatePackagePathObservation.InspectDirectoryChain(parent),
                    path => DocumentFileIntake.VerifyWindowsHandle(_file.SafeFileHandle, path), ct), ct).ConfigureAwait(false)
                : default;
            return await FinishReviewAsync(_file, _length, observation, ct).ConfigureAwait(false);
        }
        finally { Volatile.Write(ref _writing, 0); }
    }

    // Only the positively observed local missing-manifest result avoids the
    // existing digest path. Unavailable metadata is not evidence of absence.
    internal static async Task<(string? Digest, BackupArchiveReview.Summary? Contents)> FinishReviewAsync(
        Stream held, long length, BackupArchiveReview.Observation observation, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (held.Length != length) throw new IOException("The selected backup length changed.");
        if (observation.Manifest == BackupArchiveReview.ManifestPresence.Missing) return (null, null);
        held.Position = 0;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[64 * 1024];
        for (long remaining = length; remaining > 0;)
        {
            int read = await held.ReadAsync(buffer.AsMemory(0, (int)Math.Min(remaining, buffer.Length)), ct)
                .ConfigureAwait(false);
            if (read == 0) throw new EndOfStreamException("The selected backup ended before its recorded length.");
            hash.AppendData(buffer, 0, read);
            remaining -= read;
        }
        ct.ThrowIfCancellationRequested();
        if (held.Length != length) throw new IOException("The selected backup length changed.");
        return (Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant(), observation.Contents);
    }

    public void Dispose() => _file.Dispose();

    private async Task WriteAsync(Stream destination, CancellationToken ct, string? digest)
    {
        ct.ThrowIfCancellationRequested();
        if (Interlocked.CompareExchange(ref _writing, 1, 0) != 0)
            throw new IOException("The backup file already has an active upload.");
        try { await CopyExactAsync(_file, _length, destination, ct, digest).ConfigureAwait(false); }
        finally { Volatile.Write(ref _writing, 0); }
    }

    internal static async Task CopyExactAsync(Stream source, long length, Stream destination, CancellationToken ct,
        string? expectedDigest = null)
    {
        ct.ThrowIfCancellationRequested();
        if (length <= 0 || length > BackupTransferLimits.MaximumCompressedImportBytes || source.Length != length)
            throw new InvalidDataException("The selected backup length cannot be verified.");
        source.Position = 0;
        var buffer = new byte[64 * 1024];
        using var hash = expectedDigest is null ? null : IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        for (long remaining = length; remaining > 0;)
        {
            int read = await source.ReadAsync(buffer.AsMemory(0, (int)Math.Min(remaining, buffer.Length)), ct)
                .ConfigureAwait(false);
            if (read == 0) throw new EndOfStreamException("The selected backup ended before its recorded length.");
            remaining -= read;
            hash?.AppendData(buffer, 0, read);
            // Keep the final chunk until the complete compressed body matches
            // the reviewed digest. A changed upload never completes at Core.
            if (remaining == 0 && hash is not null && (source.Length != length
                || !string.Equals(Convert.ToHexString(hash.GetHashAndReset()), expectedDigest,
                    StringComparison.OrdinalIgnoreCase)))
                throw new IOException("The selected backup no longer matches the reviewed archive.");
            await destination.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
        }
        ct.ThrowIfCancellationRequested();
        if (source.Length != length) throw new IOException("The selected backup length changed.");
    }

    // One content object can be serialized once. Disposal does not retire the
    // file lease: only the UI operation may create a new explicitly approved retry.
    private sealed class UploadContent : HttpContent
    {
        private readonly BackupRestoreUpload _owner;
        private readonly string? _expectedDigest;
        private int _sent;

        internal UploadContent(BackupRestoreUpload owner, string? digest)
        {
            _owner = owner;
            _expectedDigest = digest;
            Headers.ContentType = new MediaTypeHeaderValue("application/zip");
            Headers.ContentLength = owner._length;
        }

        protected override bool TryComputeLength(out long length)
        {
            length = _owner._length;
            return true;
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken ct)
        {
            if (Interlocked.Exchange(ref _sent, 1) != 0)
                throw new IOException("A backup upload cannot be replayed automatically.");
            return _owner.WriteAsync(stream, ct, _expectedDigest);
        }
    }
}
