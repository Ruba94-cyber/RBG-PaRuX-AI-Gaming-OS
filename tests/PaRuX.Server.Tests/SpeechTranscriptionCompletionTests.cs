using System.Text.Json;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class SpeechTranscriptionCompletionTests
{
    [Theory]
    [InlineData("{\"text\":\"Ciao, mondo.\",\"language\":\"en\",\"duration\":1.25}", "Ciao, mondo.", 1.25)]
    [InlineData("{\"ok\":true,\"text\":\"\",\"duration\":0.1}", "", 0.1)]
    [InlineData("{\"text\":\"  \"}", "  ", 0)]
    public void Read_keeps_exact_text_and_elapsed_time_without_claiming_language(string json, string expected, double elapsed)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        var reported = SpeechTranscriptionCompletion.Read(document.RootElement);
        Assert.Equal(expected, reported.Text);
        Assert.Equal(elapsed, reported.DurationSeconds);
        Assert.Empty(reported.LanguageDetected);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("{\"text\":null}")]
    [InlineData("{\"text\":42}")]
    [InlineData("{\"TEXT\":\"one\"}")]
    [InlineData("{\"text\":\"one\",\"text\":\"one\"}")]
    [InlineData("{\"text\":\"one\",\"TeXt\":\"other\"}")]
    [InlineData("{\"text\":\"one\",\"duration\":\"1\"}")]
    [InlineData("{\"text\":\"one\",\"duration\":-1}")]
    [InlineData("{\"text\":\"one\",\"duration\":1e309}")]
    [InlineData("{\"text\":\"one\",\"duration\":1,\"duration\":0}")]
    [InlineData("{\"text\":\"one\",\"duration\":1,\"Duration\":0}")]
    [InlineData("{\"text\":\"one\",\"ok\":false}")]
    [InlineData("{\"text\":\"one\",\"ok\":true,\"OK\":true}")]
    [InlineData("{\"text\":\"one\",\"ok\":true,\"ok\":true}")]
    public void Malformed_or_contradictory_completion_cannot_look_successful(string json)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        var failure = Assert.Throws<InvalidOperationException>(() => SpeechTranscriptionCompletion.Read(document.RootElement));
        Assert.DoesNotContain("one", failure.Message);
    }

    [Fact]
    public void Local_warm_and_oneshot_share_a_truthful_projection_with_no_replay_after_completion()
    {
        string service = Read("src/PaRuX.Server/SpeechService.cs");
        int transcribe = service.IndexOf("private async Task<TranscribeResponse> TranscribeCoreAsync(", StringComparison.Ordinal);
        int synthesize = service.IndexOf("private async Task<SynthesizeResponse> SynthesizeCoreAsync(", transcribe, StringComparison.Ordinal);
        string csharp = service[transcribe..synthesize];
        int warm = csharp.IndexOf("GetWorker(\"transcribe\")", StringComparison.Ordinal);
        int oneShot = csharp.IndexOf("RunTranscribeOneShotAsync(audioPath, ct, generation)", StringComparison.Ordinal);
        int admit = csharp.IndexOf("_admission.Check(generation);", oneShot, StringComparison.Ordinal);
        int output = csharp.IndexOf("return SpeechTranscriptionCompletion.Read(result);", admit, StringComparison.Ordinal);
        Assert.True(warm >= 0 && oneShot > warm && admit > oneShot && output > admit);
        Assert.DoesNotContain("request.Language", csharp);
        int native = service.IndexOf("def transcribe(asr, audio_path):", StringComparison.Ordinal);
        int next = service.IndexOf("def load_tts_modules()", native, StringComparison.Ordinal);
        Assert.DoesNotContain("'language':", service[native..next]);

        string create = Read("src/PaRuX.App/Views/CreateWorkspaceView.cs");
        Assert.Contains("processed in \", \" · elaborato in ", create);
    }

    private static string Read(string relative)
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        return File.ReadAllText(Path.Combine(root.FullName, relative));
    }
}
