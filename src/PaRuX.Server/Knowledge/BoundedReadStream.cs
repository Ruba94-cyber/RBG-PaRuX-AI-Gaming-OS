namespace PaRuX.Server.Knowledge;

/// <summary>Throws instead of returning more than <c>limit</c> bytes: a decompression-bomb guard for streamed XML/JSON.</summary>
internal sealed class BoundedReadStream : Stream
{
    private const int CancellableReadBytes = 64 * 1024;
    private readonly Stream _inner;
    private readonly bool _leaveOpen;
    private readonly CancellationToken _cancellationToken;
    private long _remaining;

    public BoundedReadStream(Stream inner, long limit, bool leaveOpen = false,
        CancellationToken cancellationToken = default)
    {
        _inner = inner;
        _remaining = limit;
        _leaveOpen = leaveOpen;
        _cancellationToken = cancellationToken;
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        ValidateBufferArguments(buffer, offset, count);
        return Read(buffer.AsSpan(offset, count));
    }

    public override int Read(Span<byte> buffer)
    {
        _cancellationToken.ThrowIfCancellationRequested();
        if (buffer.IsEmpty) return 0;
        if (_remaining <= 0)
        {
            int extra = _inner.ReadByte();
            _cancellationToken.ThrowIfCancellationRequested();
            if (extra >= 0) throw new InvalidDataException("Expansion limit exceeded.");
            return 0;
        }
        int count = (int)Math.Min(buffer.Length, _remaining);
        // TarReader can drain a skipped entry without returning to the archive visitor.
        // Break that work at decompressed reads; this is not a hard decoder deadline.
        if (_cancellationToken.CanBeCanceled) count = Math.Min(count, CancellableReadBytes);
        int n = _inner.Read(buffer[..count]);
        _remaining -= n;
        _cancellationToken.ThrowIfCancellationRequested();
        return n;
    }

    protected override void Dispose(bool disposing) { if (disposing && !_leaveOpen) _inner.Dispose(); base.Dispose(disposing); }
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
