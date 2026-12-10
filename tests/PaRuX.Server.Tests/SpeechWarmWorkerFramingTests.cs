using System.Text.Json;
using PaRuX.Intelligence;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class SpeechWarmWorkerFramingTests
{
    [Fact]
    public async Task Transcribe_service_does_not_retry_a_typed_local_asset_refusal()
    {
        using var admission = new CancellationTokenSource();
        var gate = new SpeechProcessAdmission(() => false);
        int starts = 0;
        var worker = new SpeechWarmWorker("transcribe", "unused", "unused", gate,
            startInfoForTests: () =>
            {
                starts++;
                bool windows = OperatingSystem.IsWindows();
                var info = new System.Diagnostics.ProcessStartInfo(windows
                    ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe")
                    : "/bin/sh")
                {
                    UseShellExecute = false, RedirectStandardOutput = true,
                    RedirectStandardError = true, RedirectStandardInput = true
                };
                if (windows)
                {
                    info.Arguments = """/d /c echo {"ready":false,"code":"local_stt_assets_unavailable"}""";
                }
                else
                {
                    info.ArgumentList.Add("-c");
                    info.ArgumentList.Add("""printf '%s\n' '{"ready":false,"code":"local_stt_assets_unavailable"}'; exit 1""");
                }
                return info;
            }, cacheOnlyInference: true);
        using var speech = new SpeechService(gate, () => false, () => admission.Token, _ => worker);
        var request = new PaRuX.Contracts.TranscribeRequest
        {
            AudioBase64 = Convert.ToBase64String(new byte[] { 1, 2, 3, 4 }),
            FileName = "fixture.wav"
        };
        var unavailable = await Assert.ThrowsAsync<LocalSttAssetsUnavailableException>(
            () => speech.TranscribeAsync(request, CancellationToken.None));
        Assert.DoesNotContain("fixture.wav", unavailable.Message, StringComparison.Ordinal);
        Assert.Equal(1, starts);
        Assert.Null(worker.ChildProcessId);
        Assert.Equal(0, gate.TrackedCount);
    }

    [Theory]
    [InlineData("transcribe", """{"ready":false,"code":"other"}""")]
    [InlineData("synthesize", """{"ready":false,"code":"local_stt_assets_unavailable"}""")]
    [InlineData("transcribe", """{"ready":false,"code":"local_stt_assets_unavailable","detail":"untrusted"}""")]
    public void Other_readiness_errors_are_not_classified_as_stt_asset_refusal(string mode, string wire)
    {
        using JsonDocument document = JsonDocument.Parse(wire);
        Assert.Throws<InvalidDataException>(() => SpeechWarmWorker.CheckReadiness(mode, document.RootElement));
    }

    [Theory]
    [InlineData("transcribe", """{"ok":false,"code":"local_stt_assets_unavailable"}""", true)]
    [InlineData("transcribe", """{"code":"local_stt_assets_unavailable","ok":false}""", true)]
    [InlineData("transcribe", """{"code":"local_stt_assets_unavailable"}""", false)]
    [InlineData("transcribe", """{"ok":false,"code":"local_stt_assets_unavailable","error":"extra"}""", false)]
    [InlineData("transcribe", """{"ok":"false","code":"local_stt_assets_unavailable"}""", false)]
    [InlineData("transcribe", """{"ok":true,"code":"local_stt_assets_unavailable"}""", false)]
    [InlineData("transcribe", """{"ok":false,"code":"LOCAL_STT_ASSETS_UNAVAILABLE"}""", false)]
    [InlineData("transcribe", """{"ok":false,"code":1}""", false)]
    [InlineData("transcribe", """{"ok":false}""", false)]
    [InlineData("synthesize", """{"ok":false,"code":"local_stt_assets_unavailable"}""", false)]
    public void Only_an_exact_typed_transcription_response_is_classified_as_stt_asset_refusal(
        string mode, string wire, bool recognized)
    {
        using JsonDocument document = JsonDocument.Parse(wire);
        Assert.Equal(recognized, SpeechWarmWorker.IsLocalSttAssetsRefusal(mode, document.RootElement));
    }

    [Theory]
    [InlineData(503, """{"error":"Unavailable.","code":"local_stt_assets_unavailable"}""", true)]
    [InlineData(503, """{"code":"local_stt_assets_unavailable","error":"Unavailable."}""", true)]
    [InlineData(503, """{"error":"Legacy unavailable without a code."}""", false)]
    [InlineData(503, """{"error":"Unavailable.","code":"other"}""", false)]
    [InlineData(409, """{"error":"Unavailable.","code":"local_stt_assets_unavailable"}""", false)]
    [InlineData(503, """{"code":"local_stt_assets_unavailable"}""", false)]
    [InlineData(503, """{"error":"Unavailable.","code":"local_stt_assets_unavailable","details":"extra"}""", false)]
    [InlineData(503, """{"error":"Unavailable.","code":"other","code":"local_stt_assets_unavailable"}""", false)]
    [InlineData(503, """{"error":{},"code":"local_stt_assets_unavailable"}""", false)]
    [InlineData(503, """{"error":"Unavailable.","code":"LOCAL_STT_ASSETS_UNAVAILABLE"}""", false)]
    [InlineData(503, """{"error":" ","code":"local_stt_assets_unavailable"}""", false)]
    [InlineData(503, """[{"error":"Unavailable.","code":"local_stt_assets_unavailable"}]""", false)]
    [InlineData(503, """{"error":"Unavailable","code":""", false)]
    public void Only_a_bounded_exact_transcription_503_is_local_asset_unavailable(int status, string body, bool expected)
    {
        Assert.Equal(expected, PaRuX.Contracts.SpeechTranscriptionFailure.IsLocalAssetsUnavailableResponse(
            (System.Net.HttpStatusCode)status, body));
    }

    [Fact]
    public void An_oversized_transcription_failure_does_not_become_a_local_asset_refusal()
    {
        string body = "{\"code\":\"local_stt_assets_unavailable\",\"error\":\"" + new string('x', 512) + "\"}";
        Assert.False(PaRuX.Contracts.SpeechTranscriptionFailure.IsLocalAssetsUnavailableResponse(
            System.Net.HttpStatusCode.ServiceUnavailable, body));
    }

    [Theory]
    [InlineData("\n")]
    [InlineData("\r\n")]
    public async Task Readiness_and_multiple_responses_share_the_same_bounded_reader(string delimiter)
    {
        using var source = new StringReader(string.Join(delimiter,
            """{"ready":true}""", """{"ok":true,"text":"ciao"}""", """{"ok":true,"duration":2}""", ""));
        var reader = new BoundedSseLineReader(source);
        using var ready = await SpeechWarmWorker.ReadOutputAsync(reader, CancellationToken.None);
        using var text = await SpeechWarmWorker.ReadOutputAsync(reader, CancellationToken.None);
        using var voice = await SpeechWarmWorker.ReadOutputAsync(reader, CancellationToken.None);
        Assert.True(ready.RootElement.GetProperty("ready").GetBoolean());
        Assert.Equal("ciao", text.RootElement.GetProperty("text").GetString());
        Assert.Equal(2, voice.RootElement.GetProperty("duration").GetInt32());
    }

    [Theory]
    [InlineData("")]
    [InlineData("{\"ready\":true}")]
    [InlineData("{\"ok\":true,\"text\":\"unfinished string\n")]
    [InlineData("[]\n")]
    [InlineData("{\"ok\":true,\"ok\":true}\n")]
    public async Task Empty_partial_or_ambiguous_frames_are_not_acknowledged(string wire)
    {
        using var source = new StringReader(wire);
        var reader = new BoundedSseLineReader(source);
        await Assert.ThrowsAsync<InvalidDataException>(
            () => SpeechWarmWorker.ReadOutputAsync(reader, CancellationToken.None).AsTask());
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(1, false)]
    public async Task A_transcript_at_the_transport_limit_is_preserved_and_excess_is_refused(
        int excess, bool accepted)
    {
        const string prefix = "{\"ok\":true,\"text\":\"";
        const string suffix = "\"}";
        int length = BoundedSseLineReader.MaximumLineCharacters - prefix.Length - suffix.Length + excess;
        using var source = new StringReader(prefix + new string('a', length) + suffix + "\n");
        var reader = new BoundedSseLineReader(source);
        if (!accepted)
        {
            await Assert.ThrowsAsync<InvalidDataException>(
                () => SpeechWarmWorker.ReadOutputAsync(reader, CancellationToken.None).AsTask());
            return;
        }
        using JsonDocument result = await SpeechWarmWorker.ReadOutputAsync(reader, CancellationToken.None);
        Assert.Equal(length, result.RootElement.GetProperty("text").GetString()!.Length);
    }

    [Fact]
    public async Task Cancellation_before_read_does_not_consume_readiness()
    {
        using var source = new StringReader("{\"ready\":true}\n");
        var reader = new BoundedSseLineReader(source);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => SpeechWarmWorker.ReadOutputAsync(reader, new CancellationToken(true)).AsTask());
        using JsonDocument result = await SpeechWarmWorker.ReadOutputAsync(reader, CancellationToken.None);
        Assert.True(result.RootElement.GetProperty("ready").GetBoolean());
    }
}
