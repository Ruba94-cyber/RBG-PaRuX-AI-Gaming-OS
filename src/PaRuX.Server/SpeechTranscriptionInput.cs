using PaRuX.Contracts;

namespace PaRuX.Server;

/// <summary>Validates an incoming audio upload before preparing a local worker.</summary>
internal static class SpeechTranscriptionInput
{
    internal static byte[] Decode(string? encoded, CancellationToken ct, int maximumBytes = LocalTranscriptionUpload.MaximumBytes)
    {
        ct.ThrowIfCancellationRequested();
        if (maximumBytes is < 1 or > LocalTranscriptionUpload.MaximumBytes)
            throw new ArgumentOutOfRangeException(nameof(maximumBytes));
        if (encoded is null || encoded.Length == 0) throw new InvalidDataException("audioBase64 is required.");
        int encodedLimit = (maximumBytes + 2) / 3 * 4;
        if (encoded.Length > encodedLimit)
            throw new InvalidDataException("The selected audio exceeds the local transcription upload limit.");
        byte[] bytes;
        try { bytes = Convert.FromBase64String(encoded); }
        catch (FormatException) { throw new InvalidDataException("audioBase64 is not valid Base64 audio data."); }
        if (bytes.Length == 0) throw new InvalidDataException("audioBase64 decoded to an empty audio payload.");
        if (bytes.Length > maximumBytes)
            throw new InvalidDataException("The selected audio exceeds the local transcription upload limit.");
        ct.ThrowIfCancellationRequested();
        return bytes;
    }
}
