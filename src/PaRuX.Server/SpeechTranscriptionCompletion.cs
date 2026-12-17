using System.Text.Json;
using PaRuX.Contracts;

namespace PaRuX.Server;

/// <summary>Interprets the built-in Parakeet worker result, not an audio or language attestation.</summary>
internal static class SpeechTranscriptionCompletion
{
    internal static TranscribeResponse Read(JsonElement completion)
    {
        if (completion.ValueKind != JsonValueKind.Object) throw Unavailable();
        string? text = null;
        double? elapsed = null;
        bool seenOk = false;
        foreach (JsonProperty field in completion.EnumerateObject())
        {
            if (field.Name.Equals("text", StringComparison.OrdinalIgnoreCase))
            {
                if (field.Name != "text" || text is not null || field.Value.ValueKind != JsonValueKind.String)
                    throw Unavailable();
                text = field.Value.GetString();
            }
            else if (field.Name.Equals("duration", StringComparison.OrdinalIgnoreCase))
            {
                if (field.Name != "duration" || elapsed.HasValue || field.Value.ValueKind != JsonValueKind.Number
                    || !field.Value.TryGetDouble(out double seconds) || !double.IsFinite(seconds) || seconds < 0)
                    throw Unavailable();
                elapsed = seconds;
            }
            else if (field.Name.Equals("ok", StringComparison.OrdinalIgnoreCase))
            {
                if (field.Name != "ok" || seenOk || field.Value.ValueKind != JsonValueKind.True)
                    throw Unavailable();
                seenOk = true;
            }
            // Older workers echoed the request's language without detecting or passing it to Parakeet.
        }
        if (text is null) throw Unavailable();
        return new TranscribeResponse { Text = text, DurationSeconds = elapsed ?? 0 };
    }

    private static InvalidOperationException Unavailable() =>
        new("The local speech engine did not return an unambiguous transcription result.");
}
