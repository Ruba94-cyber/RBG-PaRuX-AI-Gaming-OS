using System.Buffers;

namespace PaRuX.Server.ContextGraph;

/// <summary>One ordered channel to a caller-owned verified Python worker. The caller
/// must close its process and streams on failure; a faulted channel is never reused.</summary>
internal sealed class PythonSyntaxSession(Stream requests, Stream responses, int expectedMinor)
{
    private readonly SemaphoreSlim _singleRequest = new(1, 1);
    private readonly byte[] _buffer = new byte[8192];
    private int _position;
    private int _available;
    private int _requestId;
    private bool _faulted;

    internal async Task<PythonSyntaxProtocol.Reply> ReadDeclarationsAsync(
        string source, CancellationToken cancellationToken)
    {
        await _singleRequest.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_faulted || _requestId == int.MaxValue) throw InvalidChannel();
            cancellationToken.ThrowIfCancellationRequested();
            int id = _requestId + 1;
            byte[]? request = PythonSyntaxProtocol.BuildRequest(id, source);
            if (request is null) return new PythonSyntaxProtocol.Reply("limit", null);
            _requestId = id;
            try
            {
                await requests.WriteAsync(request, cancellationToken).ConfigureAwait(false);
                await requests.FlushAsync(cancellationToken).ConfigureAwait(false);
                ReadOnlyMemory<byte> frame = await ReadFrameAsync(cancellationToken).ConfigureAwait(false);
                PythonSyntaxProtocol.Reply result = PythonSyntaxProtocol.ReadReply(id, source, frame, expectedMinor);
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
        var line = new ArrayBufferWriter<byte>();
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
            if (count > PythonSyntaxProtocol.MaximumFrameBytes - line.WrittenCount) throw InvalidChannel();
            line.Write(_buffer.AsSpan(_position, count));
            _position = delimiter < 0 ? _available : delimiter + 1;
            if (delimiter >= 0) return line.WrittenMemory;
        }
    }

    private static InvalidDataException InvalidChannel() => new("The Python AST worker channel is unavailable.");
}
