using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class SpeechTranscriptionInputTests
{
    [Theory]
    [InlineData("AQID", 3)]
    [InlineData("AQI=", 2)]
    [InlineData(" AQID ", 4)]
    public void Valid_audio_is_forwarded_unchanged_under_the_shared_limit(string encoded, int limit)
    {
        Assert.Equal(Convert.FromBase64String(encoded), SpeechTranscriptionInput.Decode(encoded, CancellationToken.None, limit));
    }

    [Theory]
    [InlineData(null, 3, "required")]
    [InlineData("", 3, "required")]
    [InlineData("    ", 3, "empty")]
    [InlineData("!!!!", 3, "not valid Base64")]
    [InlineData("AQ", 3, "not valid Base64")]
    [InlineData("AQIDBA==", 3, "upload limit")]
    [InlineData("AQID", 2, "upload limit")]
    public void Missing_malformed_empty_and_over_bound_audio_are_refused(string? encoded, int limit, string message)
    {
        var failure = Assert.Throws<InvalidDataException>(() =>
            SpeechTranscriptionInput.Decode(encoded, CancellationToken.None, limit));
        Assert.Contains(message, failure.Message);
    }

    [Fact]
    public void Retired_admission_does_not_decode_an_input()
    {
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        Assert.Throws<OperationCanceledException>(() => SpeechTranscriptionInput.Decode("!!!!", stop.Token));
    }

    [Fact]
    public void Core_validates_audio_before_preparing_its_script_or_staging()
    {
        const string relative = "src/PaRuX.Server/SpeechService.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string source = File.ReadAllText(Path.Combine(root.FullName, relative));
        int start = source.IndexOf("private async Task<TranscribeResponse> TranscribeCoreAsync(", StringComparison.Ordinal);
        int next = source.IndexOf("private async Task<SynthesizeResponse> SynthesizeCoreAsync(", start, StringComparison.Ordinal);
        string transcribe = source[start..next];
        int admission = transcribe.IndexOf("_admission.Capture();", StringComparison.Ordinal);
        int decode = transcribe.IndexOf("SpeechTranscriptionInput.Decode(request.AudioBase64, ct);", StringComparison.Ordinal);
        int script = transcribe.IndexOf("PrepareScript(ct);", StringComparison.Ordinal);
        int stage = transcribe.IndexOf("SpeechTranscriptionInput.StageForLocalWorkerAsync(audioPath, audioBytes,", StringComparison.Ordinal);
        int worker = transcribe.IndexOf("GetWorker(\"transcribe\")", StringComparison.Ordinal);
        Assert.True(admission >= 0 && decode > admission && script > decode && stage > script && worker > stage);
        Assert.Equal(45L * 1024 * 1024, LocalTranscriptionUpload.MaximumBytes);
    }
}
