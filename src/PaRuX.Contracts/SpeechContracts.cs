using System.Net;
using System.Text.Json;

namespace PaRuX.Contracts;

public static class SpeechTranscriptionFailure
{
    /// <summary>The compatible local files are missing or could not be verified safely.</summary>
    public const string LocalAssetsUnavailable = "local_stt_assets_unavailable";

    /// <summary>Recognize only the bounded local-asset refusal envelope from the transcription endpoint.</summary>
    public static bool IsLocalAssetsUnavailableResponse(HttpStatusCode status, string? json)
        => SpeechAssetFailureResponse.Matches(status, json, LocalAssetsUnavailable);
}

public static class SpeechSynthesisFailure
{
    public const string LocalAssetsUnavailable = "speech_assets_missing";

    public static bool IsLocalAssetsUnavailableResponse(HttpStatusCode status, string? json) =>
        SpeechAssetFailureResponse.Matches(status, json, LocalAssetsUnavailable);
}

internal static class SpeechAssetFailureResponse
{
    internal static bool Matches(HttpStatusCode status, string? json, string expectedCode)
    {
        if (status != HttpStatusCode.ServiceUnavailable || json is not { Length: > 0 and <= 512 })
            return false;
        try
        {
            using JsonDocument document = JsonDocument.Parse(json, new()
            {
                AllowDuplicateProperties = false,
                MaxDepth = 2
            });
            JsonElement root = document.RootElement;
            return root.ValueKind == JsonValueKind.Object && root.EnumerateObject().Count() == 2
                && root.TryGetProperty("code", out JsonElement code) && code.ValueKind == JsonValueKind.String
                && code.GetString() == expectedCode
                && root.TryGetProperty("error", out JsonElement error) && error.ValueKind == JsonValueKind.String
                && !string.IsNullOrWhiteSpace(error.GetString());
        }
        catch (JsonException) { return false; }
    }
}

// ---- Speech: local STT (Parakeet-TDT-0.6B-v3) and TTS (Kokoro-82M) via a managed
// ---- Python venv outside the repo, same arm's-length pattern as Training Lab. ----

public sealed class SpeechEngineStatus
{
    public bool SttInstalled { get; set; }
    public bool TtsInstalled { get; set; }
}

public sealed class TranscribeRequest
{
    /// <summary>Base64-encoded audio (wav/mp3/etc - decoded by the Python side via soundfile/ffmpeg).</summary>
    public string AudioBase64 { get; set; } = string.Empty;
    public string FileName { get; set; } = "audio.wav";
    /// <summary>Optional legacy language hint. The built-in Parakeet path does not use this hint.</summary>
    public string Language { get; set; } = string.Empty;
}

public sealed class TranscribeResponse
{
    public string Text { get; set; } = string.Empty;
    /// <summary>Detected language when supported. The built-in Parakeet path leaves this empty.</summary>
    public string LanguageDetected { get; set; } = string.Empty;
    /// <summary>Worker processing time, not the duration of the submitted audio; zero when unavailable.</summary>
    public double DurationSeconds { get; set; }
}

public sealed class SynthesizeRequest
{
    public string Text { get; set; } = string.Empty;
    /// <summary>Kokoro voice id, e.g. "af_heart", "if_sara" (Italian). Empty uses the default.</summary>
    public string Voice { get; set; } = string.Empty;
}

public sealed class SynthesizeResponse
{
    public string FileName { get; set; } = string.Empty;
    public string MediaType { get; set; } = "audio/wav";
    public string Base64Data { get; set; } = string.Empty;
    public double DurationSeconds { get; set; }
}

/// <summary>
/// One frame from the v2 continuous TTS endpoint. Audio frames carry little-endian signed PCM16,
/// mono, base64 encoded; start/done/error frames carry no audio payload. RequestId and Sequence are
/// mandatory protocol identity so a client that barges in can reject late frames from an older turn.
/// </summary>
public sealed class SpeechStreamFrame
{
    /// <summary>"start" | "audio" | "done" | "error".</summary>
    public string Type { get; set; } = string.Empty;
    public string RequestId { get; set; } = string.Empty;
    public int Sequence { get; set; }
    public int SampleRate { get; set; } = 24_000;
    public int Channels { get; set; } = 1;
    public string Format { get; set; } = "pcm_s16le";
    public string Base64Data { get; set; } = string.Empty;
    public int Samples { get; set; }
    public long TtfaMilliseconds { get; set; }
    public double DurationSeconds { get; set; }
    /// <summary>Optional stable classification for a terminal error; older servers may omit it.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? ErrorCode { get; set; }
    public string? Error { get; set; }
}