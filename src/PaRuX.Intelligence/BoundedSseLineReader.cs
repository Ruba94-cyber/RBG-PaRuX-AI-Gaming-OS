using System.Text;

namespace PaRuX.Intelligence;

/// <summary>
/// Read SSE text with a strict in-flight memory bound. StreamReader.ReadLineAsync
/// allocates the entire line before the caller can check its length. A corrupted
/// local provider could therefore send a multi-megabyte token/tool-argument line.
/// This reader checks each chunk BEFORE appending and recognizes LF, CRLF and CR.
/// </summary>
public sealed class BoundedSseLineReader
{
    public const int MaximumLineCharacters = 512 * 1024;
    private readonly TextReader _reader;
    private readonly char[] _buffer = new char[4 * 1024];
    private int _position;
    private int _available;
    private bool _skipFollowingLf;

    public BoundedSseLineReader(TextReader reader) => _reader = reader;

    public readonly record struct SseLine(string Text, bool IsTerminated);

    // Keep legacy consumers unchanged. Callers that interpret a terminal
    // signal can ask whether an actual line delimiter was observed.
    public async ValueTask<string?> ReadLineAsync(CancellationToken cancellationToken) =>
        (await ReadFramedLineAsync(cancellationToken).ConfigureAwait(false))?.Text;

    public async ValueTask<SseLine?> ReadFramedLineAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var line = new StringBuilder();
        while (true)
        {
            if (_position >= _available)
            {
                _available = await _reader.ReadAsync(_buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                _position = 0;
                if (_available == 0) return line.Length == 0 ? null : new SseLine(line.ToString(), IsTerminated: false);
            }

            if (_skipFollowingLf)
            {
                _skipFollowingLf = false;
                if (_buffer[_position] == '\n') { _position++; continue; }
            }

            int end = _position;
            while (end < _available && _buffer[end] != '\n' && _buffer[end] != '\r') end++;
            int length = end - _position;
            if (length > MaximumLineCharacters - line.Length) throw new SseLineTooLongException();
            line.Append(_buffer, _position, length);
            _position = end;
            if (_position < _available)
            {
                _skipFollowingLf = _buffer[_position++] == '\r';
                return new SseLine(line.ToString(), IsTerminated: true);
            }
        }
    }
    /// <summary>Discards buffered trailing data and drains the transport within the existing buffer.</summary>
    internal async ValueTask DrainToEndAsync(CancellationToken cancellationToken)
    {
        _position = _available;
        do
        {
            cancellationToken.ThrowIfCancellationRequested();
            _available = await _reader.ReadAsync(_buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
            _position = _available;
        }
        while (_available != 0);
        cancellationToken.ThrowIfCancellationRequested();
    }

}

public sealed class SseLineTooLongException() : IOException("The model emitted an oversized SSE message.") { }

