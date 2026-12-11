using System.Text.Json;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class SpeechSynthesisAttemptTests : IDisposable
{
    private readonly DirectoryInfo _work = Directory.CreateTempSubdirectory("speech-attempt-fixture-");

    private static JsonElement Complete(int duration) => JsonSerializer.SerializeToElement(new { duration });

    [Fact]
    public async Task Warm_success_uses_its_own_output_without_retrying()
    {
        var result = await SpeechSynthesisAttempt.ExecuteAsync(_work.FullName,
            async (file, token) =>
            {
                Assert.Equal(SpeechSynthesisAttempt.WarmOutputName, Path.GetFileName(file));
                await File.WriteAllBytesAsync(file, new byte[] { 1, 2 }, token);
                return Complete(1);
            }, (_, _) => throw new InvalidOperationException("No retry was expected."), default);
        Assert.Equal(1, result.Result.GetProperty("duration").GetInt32());
        Assert.Equal(new byte[] { 1, 2 }, result.Audio);
    }

    [Fact]
    public async Task Fallback_success_never_reuses_warm_attempt_bytes()
    {
        string? warmPath = null;
        var result = await SpeechSynthesisAttempt.ExecuteAsync(_work.FullName,
            async (file, token) =>
            {
                warmPath = file;
                await File.WriteAllBytesAsync(file, new byte[] { 1, 2 }, token);
                throw new IOException("Synthetic warm completion failed.");
            },
            async (file, token) =>
            {
                Assert.NotEqual(warmPath, file);
                Assert.Equal(SpeechSynthesisAttempt.FallbackOutputName, Path.GetFileName(file));
                Assert.False(File.Exists(file));
                await File.WriteAllBytesAsync(file, new byte[] { 3, 4 }, token);
                return Complete(2);
            }, default);
        Assert.Equal(2, result.Result.GetProperty("duration").GetInt32());
        Assert.Equal(new byte[] { 3, 4 }, result.Audio);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Fallback_report_without_own_audio_refuses_even_if_warm_wrote(bool createsEmptyFile)
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            SpeechSynthesisAttempt.ExecuteAsync(_work.FullName,
                async (file, token) =>
                {
                    await File.WriteAllBytesAsync(file, new byte[] { 1, 2 }, token);
                    throw new IOException("Synthetic warm completion failed.");
                },
                async (file, token) =>
                {
                    if (createsEmptyFile) await File.WriteAllBytesAsync(file, Array.Empty<byte>(), token);
                    return Complete(2);
                }, default));
        Assert.Contains("The speech engine produced no", error.Message);
    }

    [Fact]
    public async Task Cancelled_warm_request_does_not_spend_a_one_shot_attempt()
    {
        using var cts = new CancellationTokenSource();
        int retries = 0;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            SpeechSynthesisAttempt.ExecuteAsync(_work.FullName,
                (_, _) =>
                {
                    cts.Cancel();
                    throw new IOException("Synthetic cancelled pipe.");
                }, (_, _) =>
                {
                    retries++;
                    return Task.FromResult(Complete(2));
                }, cts.Token));
        Assert.Equal(0, retries);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Verified_local_asset_refusal_never_retries_or_consumes_partial_audio(bool cancelled)
    {
        using var cts = new CancellationTokenSource();
        Task Dispatch() => SpeechSynthesisAttempt.ExecuteAsync(_work.FullName,
            async (file, _) =>
            {
                await File.WriteAllBytesAsync(file, new byte[] { 1, 2 });
                if (cancelled) cts.Cancel();
                throw new LocalSpeechAssetsUnavailableException();
            }, (_, _) => throw new IOException("An asset refusal must not dispatch the fallback."), cts.Token);

        if (cancelled)
            await Assert.ThrowsAnyAsync<OperationCanceledException>(Dispatch);
        else
            await Assert.ThrowsAsync<LocalSpeechAssetsUnavailableException>(Dispatch);
        Assert.False(File.Exists(Path.Combine(_work.FullName, SpeechSynthesisAttempt.FallbackOutputName)));
    }

    [Theory]
    [InlineData("synthesize", """{"ok":false,"code":"speech_assets_missing"}""", true)]
    [InlineData("transcribe", """{"ok":false,"code":"speech_assets_missing"}""", false)]
    [InlineData("synthesize", """{"ok":true,"code":"speech_assets_missing"}""", false)]
    [InlineData("synthesize", """{"ok":false,"code":"local_stt_assets_unavailable"}""", false)]
    [InlineData("synthesize", """{"ok":false,"ok":true,"code":"speech_assets_missing"}""", false)]
    [InlineData("synthesize", """{"ok":false,"code":"speech_assets_missing","duration":1}""", false)]
    [InlineData("synthesize", "null", false)]
    public void Only_the_exact_synthesis_asset_refusal_is_terminal(string mode, string json, bool expected) =>
        Assert.Equal(expected, OfflineKokoroWorkerPolicy.IsMissingAssetsReply(mode, JsonSerializer.Deserialize<JsonElement>(json)));

    [Theory]
    [InlineData(503, """{"error":"local fixture","code":"speech_assets_missing"}""", true)]
    [InlineData(409, """{"error":"local fixture","code":"speech_assets_missing"}""", false)]
    [InlineData(503, """{"error":"local fixture","code":"local_stt_assets_unavailable"}""", false)]
    [InlineData(503, """{"error":"","code":"speech_assets_missing"}""", false)]
    [InlineData(503, """{"error":"a","error":"b","code":"speech_assets_missing"}""", false)]
    [InlineData(503, """{"error":"local fixture","code":"speech_assets_missing","duration":1}""", false)]
    public void Preview_can_distinguish_only_the_typed_unavailable_http_response(int status, string json, bool expected) =>
        Assert.Equal(expected, PaRuX.Contracts.SpeechSynthesisFailure.IsLocalAssetsUnavailableResponse((System.Net.HttpStatusCode)status, json));

    [Fact]
    public void The_service_dispatches_both_attempts_with_the_same_selected_voice()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "PaRuX.sln")))
            directory = directory.Parent;
        Assert.NotNull(directory);
        string source = File.ReadAllText(Path.Combine(directory.FullName, "src", "PaRuX.Server", "SpeechService.cs"));
        int begin = source.IndexOf("private async Task<SynthesizeResponse> SynthesizeCoreAsync", StringComparison.Ordinal);
        Assert.True(begin >= 0);
        int end = source.IndexOf("public bool StopWorkersForGaming()", begin, StringComparison.Ordinal);
        Assert.True(end > begin);
        string dispatch = source[begin..end];
        Assert.Contains("SpeechSynthesisAttempt.ExecuteAsync(work.FullName", dispatch);
        Assert.Contains("textPath = textArgPath", dispatch);
        Assert.Contains("voice,", dispatch);
        Assert.Contains("RunSynthesizeOneShotAsync(textArgPath, voice, outputPath, token, generation)", dispatch);
        Assert.Contains("_admission.Check(generation);", dispatch);
    }

    public void Dispose() => _work.Delete(recursive: true);
}
