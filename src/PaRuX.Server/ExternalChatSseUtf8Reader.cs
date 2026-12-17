using System.Buffers;
using System.Text;
using PaRuX.Intelligence;

namespace PaRuX.Server;

/// <summary>
/// A byte-framed UTF-8 SSE reader. Decode only the current line, so malformed bytes
/// later in the same transport read cannot invalidate a previously complete message.
/// </summary>
internal sealed class ExternalChatSseUtf8Reader(Stream stream)
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private const int MaximumLineBytes = BoundedSseLineReader.MaximumLineCharacters * 3;
    private readonly byte[] _buffer = new byte[4096];
    private int _position;
    private int _available;
    private bool _skipFollowingLf;
    private bool _firstLine = true;

    internal async ValueTask<BoundedSseLineReader.SseLine?> ReadFramedLineAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArrayBufferWriter<byte>? line = null;
        while (true)
        {
            if (_position == _available)
            {
                _available = await stream.ReadAsync(_buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                _position = 0;
                if (_available == 0)
                    return line is null ? null : Decode(line.WrittenSpan, terminated: false);
            }

            if (_skipFollowingLf)
            {
                _skipFollowingLf = false;
                if (_buffer[_position] == '\n') { _position++; continue; }
            }

            ReadOnlySpan<byte> pending = _buffer.AsSpan(_position, _available - _position);
            int terminator = pending.IndexOfAny((byte)'\r', (byte)'\n');
            bool terminated = terminator >= 0;
            int length = terminated ? terminator : pending.Length;
            int limit = MaximumLineBytes + (_firstLine ? 3 : 0);

            _position += length;
            if (terminated) _skipFollowingLf = _buffer[_position++] == '\r';
            if (length > limit - (line?.WrittenCount ?? 0)) throw new SseLineTooLongException();

            // The common case fits wholly inside the transport buffer and needs no byte copy.
            if (terminated && line is null) return Decode(pending[..length], terminated: true);
            if (length > 0)
            {
                line ??= new(length);
                pending[..length].CopyTo(line.GetSpan(length));
                line.Advance(length);
            }
            if (terminated) return Decode(line!.WrittenSpan, terminated: true);
        }
    }

    private BoundedSseLineReader.SseLine Decode(ReadOnlySpan<byte> bytes, bool terminated)
    {
        if (_firstLine && bytes.StartsWith("\uFEFF"u8)) bytes = bytes[3..];
        _firstLine = false;

        // Decode once within the byte ceiling, then enforce the original character bound.
        string text = StrictUtf8.GetString(bytes);
        if (text.Length > BoundedSseLineReader.MaximumLineCharacters) throw new SseLineTooLongException();
        return new(text, terminated);
    }
}
