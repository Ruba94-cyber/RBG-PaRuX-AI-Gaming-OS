using System.Security.Cryptography;

namespace PaRuX.Server;

/// <summary>Sequential ZIP output budget. Owns neither the staging file nor its publication.</summary>
internal sealed class BoundedBackupArchiveWriter(Stream destination, long limit, CancellationToken operationToken,
    IncrementalHash? writtenHash = null) : Stream
{
    private long _written;

    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => destination.CanWrite;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Flush() => destination.Flush();
    public override Task FlushAsync(CancellationToken ct) => destination.FlushAsync(ct);

    private void Admit(int count, CancellationToken ct)
    {
        operationToken.ThrowIfCancellationRequested();
        ct.ThrowIfCancellationRequested();
        if (count > limit - _written)
            throw new InvalidDataException("This backup would exceed the 8 GiB import limit.");
    }

    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        Admit(buffer.Length, CancellationToken.None);
        destination.Write(buffer);
        writtenHash?.AppendData(buffer);
        _written += buffer.Length;
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
        WriteAsync(buffer.AsMemory(offset, count), ct).AsTask();

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
    {
        Admit(buffer.Length, ct);
        await destination.WriteAsync(buffer, ct).ConfigureAwait(false);
        writtenHash?.AppendData(buffer.Span);
        _written += buffer.Length;
    }
}
