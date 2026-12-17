using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Contracts;

namespace PaRuX.Services;

/// <summary>Bounded byte projection for the local v2 UTF-8, newline-terminated speech protocol.</summary>
internal static class SpeechNdjsonTransport
{
    // The Create artifact path supports larger PCM chunks than a short desktop preview.
    internal const int ArtifactMaxFrameBytes = 8 * 1024 * 1024;
    internal const int PlaybackMaxFrameBytes = 1024 * 1024;
    private const int ReadBufferBytes = 8192;
    private const int MaxConsecutiveBlankLines = 32;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false,
        AllowDuplicateProperties = false,
        NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.Strict
    };

    [Flags]
    private enum FrameFields
    {
        Type = 1, RequestId = 2, Sequence = 4, SampleRate = 8, Channels = 16, Format = 32,
        Base64Data = 64, Samples = 128, Ttfa = 256, Duration = 512, ErrorCode = 1024, Error = 2048,
        Identity = Type | RequestId | Sequence, Pcm = SampleRate | Channels | Format,
        Audio = Base64Data | Samples
    }

    private static readonly Dictionary<string, (string Canonical, FrameFields Field)> KnownFields =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["type"] = ("type", FrameFields.Type), ["requestId"] = ("requestId", FrameFields.RequestId),
            ["sequence"] = ("sequence", FrameFields.Sequence), ["sampleRate"] = ("sampleRate", FrameFields.SampleRate),
            ["channels"] = ("channels", FrameFields.Channels), ["format"] = ("format", FrameFields.Format),
            ["base64Data"] = ("base64Data", FrameFields.Base64Data), ["samples"] = ("samples", FrameFields.Samples),
            ["ttfaMilliseconds"] = ("ttfaMilliseconds", FrameFields.Ttfa), ["durationSeconds"] = ("durationSeconds", FrameFields.Duration),
            ["errorCode"] = ("errorCode", FrameFields.ErrorCode), ["error"] = ("error", FrameFields.Error)
        };

    internal static async IAsyncEnumerable<SpeechStreamFrame> ReadFramesAsync(Stream stream,
        string expectedRequestId, int maxFrameBytes,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (maxFrameBytes <= 0 || maxFrameBytes > ArtifactMaxFrameBytes)
            throw new ArgumentOutOfRangeException(nameof(maxFrameBytes));
        if (string.IsNullOrWhiteSpace(expectedRequestId))
            throw new InvalidDataException("The local speech stream has no request identity.");

        var readBuffer = new byte[Math.Min(ReadBufferBytes, maxFrameBytes + 1)];
        var line = new byte[Math.Min(ReadBufferBytes, maxFrameBytes)];
        int length = 0, cursor = 0, available = 0, sequence = 0, blankLines = 0;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (cursor == available)
            {
                // At the cap, read at most one byte: only LF may follow a full-sized frame.
                available = await stream.ReadAsync(readBuffer.AsMemory(0,
                    Math.Min(readBuffer.Length, maxFrameBytes - length + 1)), cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                cursor = 0;
                if (available == 0)
                    throw new InvalidDataException(length == 0
                        ? "Local speech stream ended without a terminal frame."
                        : "Local speech stream ended with an unterminated frame.");
            }

            int separator = readBuffer.AsSpan(cursor, available - cursor).IndexOf((byte)'\n');
            int count = separator < 0 ? available - cursor : separator;
            if (count > maxFrameBytes - length)
                throw new InvalidDataException("Local speech frame exceeds its byte limit.");
            int needed = length + count;
            if (needed > line.Length)
                Array.Resize(ref line, Math.Min(maxFrameBytes, Math.Max(needed, line.Length * 2)));
            readBuffer.AsSpan(cursor, count).CopyTo(line.AsSpan(length));
            length = needed;
            cursor += count;
            if (separator < 0) continue;

            ++cursor; // Consume LF. A preceding CR in CRLF is JSON whitespace.
            if (IsBlank(line.AsSpan(0, length)))
            {
                length = 0;
                if (++blankLines > MaxConsecutiveBlankLines)
                    throw new InvalidDataException("Too many blank local speech lines.");
                continue;
            }
            blankLines = 0;
            SpeechStreamFrame frame = ParseFrame(line.AsSpan(0, length));
            length = 0;
            if (!string.Equals(frame.RequestId, expectedRequestId, StringComparison.Ordinal) || frame.Sequence != sequence)
                throw new InvalidDataException("Local speech frame does not match the current request or sequence.");
            if (sequence == 0 ? frame.Type != "start" : frame.Type is not ("audio" or "done" or "error"))
                throw new InvalidDataException("Unexpected local speech frame type.");
            ++sequence;
            cancellationToken.ThrowIfCancellationRequested();
            yield return frame;
            if (frame.Type is "done" or "error") yield break;
        }
    }

    private static SpeechStreamFrame ParseFrame(ReadOnlySpan<byte> bytes)
    {
        try
        {
            // Validate all bytes, including unused JSON properties. Deserializing the UTF-8 bytes
            // directly avoids first allocating a potentially multi-megabyte UTF-16 line.
            _ = StrictUtf8.GetCharCount(bytes);
            FrameFields explicitFields = ReadExplicitFields(bytes);
            var frame = JsonSerializer.Deserialize<SpeechStreamFrame>(bytes, Json)
                ?? throw new InvalidDataException("Empty local speech frame.");
            FrameFields required = FrameFields.Identity;
            if (frame.Type is "start" or "audio" or "done") required |= FrameFields.Pcm;
            if (frame.Type == "audio") required |= FrameFields.Audio;
            if ((explicitFields & required) != required)
                throw new InvalidDataException("The local speech frame omitted required identity or PCM metadata.");
            return frame;
        }
        catch (Exception ex) when (ex is DecoderFallbackException or JsonException)
        {
            throw new InvalidDataException("Invalid UTF-8 or JSON in a local speech frame.");
        }
    }

    private static FrameFields ReadExplicitFields(ReadOnlySpan<byte> bytes)
    {
        // Inspect only field names; never duplicate the audio value or unknown
        // metadata. Unknown unrelated fields are still allowed for compatibility.
        var reader = new Utf8JsonReader(bytes);
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            throw new InvalidDataException("Expected an object in the local speech stream.");
        FrameFields found = 0;
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            // Even a fully escaped spelling of every known name fits this limit.
            if (reader.ValueSpan.Length <= 128 && reader.GetString() is { } name
                && KnownFields.TryGetValue(name, out var known))
            {
                if (!string.Equals(known.Canonical, name, StringComparison.Ordinal) || (found & known.Field) != 0)
                    throw new InvalidDataException("The local speech frame has ambiguous metadata.");
                found |= known.Field;
            }
            if (!reader.Read()) throw new InvalidDataException("The local speech frame has no field value.");
            reader.Skip();
        }
        if (reader.TokenType != JsonTokenType.EndObject || reader.Read())
            throw new InvalidDataException("Expected exactly one local speech frame per line.");
        return found;
    }

    private static bool IsBlank(ReadOnlySpan<byte> line)
    {
        foreach (byte value in line)
            if (value is not ((byte)' ' or (byte)'\t' or (byte)'\r')) return false;
        return true;
    }
}
