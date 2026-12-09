using System.Buffers;

namespace PaRuX.Server.ContextGraph;

/// <summary>One ordered channel to a caller-owned verified TypeScript worker. The caller
/// must close its process and streams on failure; a faulted channel is never reused.</summary>
internal sealed class TypeScriptSyntaxSession(Stream requests, Stream responses)
{
    private readonly SemaphoreSlim _singleRequest = new(1, 1);
    private readonly byte[] _buffer = new byte[8192];
    private int _position;
    private int _available;
    private int _requestId;
    private bool _faulted;

    internal async Task<TypeScriptSyntaxProtocol.Reply> ReadDeclarationsAsync(
        string extension, string source, CancellationToken cancellationToken)
    {
        await _singleRequest.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_faulted || _requestId == int.MaxValue) throw InvalidChannel();
            cancellationToken.ThrowIfCancellationRequested();
            int id = _requestId + 1;
            byte[] request = TypeScriptSyntaxProtocol.BuildRequest(id, extension, source);
            _requestId = id;
            try
            {
                await requests.WriteAsync(request, cancellationToken).ConfigureAwait(false);
                await requests.FlushAsync(cancellationToken).ConfigureAwait(false);
                ReadOnlyMemory<byte> frame = await ReadFrameAsync(cancellationToken).ConfigureAwait(false);
                TypeScriptSyntaxProtocol.Reply result = TypeScriptSyntaxProtocol.ReadReply(id, source, frame);
                cancellationToken.ThrowIfCancellationRequested();
                return result;
            }
            catch
            {
                // A failed exchange may already have written bytes or consumed part
                // of a frame. Never send another request on that channel.
                _faulted = true;
                throw;
            }
        }
        finally { _singleRequest.Release(); }
    }

    private async ValueTask<ReadOnlyMemory<byte>> ReadFrameAsync(CancellationToken cancellationToken)
    {
        ArrayBufferWriter<byte>? line = null;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_position == _available)
            {
                _available = await responses.ReadAsync(_buffer, cancellationToken).ConfigureAwait(false);
                _position = 0;
                if (_available == 0) throw InvalidChannel();
            }

            int delimiter = Array.IndexOf(_buffer, (byte)'\n', _position, _available - _position);
            int end = delimiter < 0 ? _available : delimiter;
            int count = end - _position;
            if (count > TypeScriptSyntaxProtocol.MaximumFrameBytes - (line?.WrittenCount ?? 0)) throw InvalidChannel();
            if (line is null && delimiter >= 0)
            {
                // The caller parses while holding the single-request lease.
                // No subsequent read can overwrite this borrowed buffer yet.
                ReadOnlyMemory<byte> complete = _buffer.AsMemory(_position, count);
                _position = delimiter + 1;
                return complete;
            }
            (line ??= new ArrayBufferWriter<byte>()).Write(_buffer.AsSpan(_position, count));
            _position = delimiter < 0 ? _available : delimiter + 1;
            if (delimiter >= 0) return line.WrittenMemory;
        }
    }

    private static InvalidDataException InvalidChannel() => new("The TypeScript syntax worker channel is unavailable.");
}
