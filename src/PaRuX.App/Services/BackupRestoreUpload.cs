using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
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

    internal HttpContent CreateContent() => new UploadContent(this);

    public void Dispose() => _file.Dispose();

    private async Task WriteAsync(Stream destination, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (Interlocked.CompareExchange(ref _writing, 1, 0) != 0)
            throw new IOException("The backup file already has an active upload.");
        try { await CopyExactAsync(_file, _length, destination, ct).ConfigureAwait(false); }
        finally { Volatile.Write(ref _writing, 0); }
    }

    internal static async Task CopyExactAsync(Stream source, long length, Stream destination, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (length <= 0 || length > BackupTransferLimits.MaximumCompressedImportBytes || source.Length != length)
            throw new InvalidDataException("The selected backup length cannot be verified.");
        source.Position = 0;
        var buffer = new byte[64 * 1024];
        for (long remaining = length; remaining > 0;)
        {
            int read = await source.ReadAsync(buffer.AsMemory(0, (int)Math.Min(remaining, buffer.Length)), ct)
                .ConfigureAwait(false);
            if (read == 0) throw new EndOfStreamException("The selected backup ended before its recorded length.");
            await destination.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            remaining -= read;
        }
        ct.ThrowIfCancellationRequested();
        if (source.Length != length) throw new IOException("The selected backup length changed.");
    }

    // One content object can be serialized once. Disposal does not retire the
    // file lease: only the UI operation may create a new explicitly approved retry.
    private sealed class UploadContent : HttpContent
    {
        private readonly BackupRestoreUpload _owner;
        private int _sent;

        internal UploadContent(BackupRestoreUpload owner)
        {
            _owner = owner;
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
            return _owner.WriteAsync(stream, ct);
        }
    }
}
