using System;
using System.IO;
using System.Net.WebSockets;
using System.Text.Json;

namespace PaRuX.Services;

internal sealed class BrowserCdpMessageBuffer : IDisposable
{
    internal const int MaximumMessageBytes = 32 * 1024 * 1024;
    private const int InitialBufferBytes = 64 * 1024;
    private const int RetainedBufferBytes = 1024 * 1024;
    private readonly MemoryStream _message = new(InitialBufferBytes);
    private readonly int _maximumBytes;

    internal BrowserCdpMessageBuffer(int maximumBytes = MaximumMessageBytes)
    {
        if (maximumBytes <= 0 || maximumBytes > MaximumMessageBytes)
            throw new ArgumentOutOfRangeException(nameof(maximumBytes));
        _maximumBytes = maximumBytes;
    }

    internal void Append(WebSocketMessageType type, ReadOnlySpan<byte> fragment)
    {
        if (type != WebSocketMessageType.Text)
            throw new InvalidDataException("Developer browser CDP requires a text frame.");
        if (fragment.Length > _maximumBytes - _message.Length)
            throw new InvalidDataException("Developer browser CDP frame exceeded its message limit.");
        _message.Write(fragment);
    }

    // The returned document borrows the buffer. Dispose it before resetting for another message.
    internal JsonDocument Parse()
    {
        JsonDocument doc = JsonDocument.Parse(_message.GetBuffer().AsMemory(0, (int)_message.Length),
            new JsonDocumentOptions { MaxDepth = 64, AllowDuplicateProperties = false });
        if (doc.RootElement.ValueKind == JsonValueKind.Object)
            return doc;
        doc.Dispose();
        throw new InvalidDataException("Developer browser CDP requires a JSON object.");
    }

    internal void Reset()
    {
        _message.SetLength(0);
        if (_message.Capacity > RetainedBufferBytes) _message.Capacity = InitialBufferBytes;
    }

    public void Dispose() => _message.Dispose();
}
