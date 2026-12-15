using System.Buffers.Binary;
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
                await File.WriteAllBytesAsync(file, Wave(24_000, value: 42), token);
                return Complete(1);
            }, (_, _) => throw new InvalidOperationException("No retry was expected."), default);
        Assert.Equal(1, result.Result.GetProperty("duration").GetInt32());
        Assert.Equal(Wave(24_000, value: 42), result.Audio);
        Assert.Equal(1, result.DurationSeconds);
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
                await File.WriteAllBytesAsync(file, Wave(48_000, value: 93), token);
                return Complete(2);
            }, default);
        Assert.Equal(2, result.Result.GetProperty("duration").GetInt32());
        Assert.Equal(Wave(48_000, value: 93), result.Audio);
        Assert.Equal(2, result.DurationSeconds);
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

    [Theory]
    [InlineData("not-wave")]
    [InlineData("broken-riff-length")]
    [InlineData("truncated")]
    [InlineData("wrong-sample-rate")]
    [InlineData("wrong-channel-count")]
    [InlineData("wrong-block-alignment")]
    [InlineData("empty-pcm")]
    [InlineData("uneven-pcm")]
    [InlineData("two-data-chunks")]
    [InlineData("missing-worker-duration")]
    [InlineData("wrong-worker-duration")]
    [InlineData("negative-worker-duration")]
    [InlineData("duplicate-worker-duration")]
    [InlineData("aliased-worker-duration")]
    public async Task Invalid_warm_success_cannot_produce_a_playable_response_or_dispatch_a_new_attempt(string defect)
    {
        byte[] bytes = Wave(48, value: 42);
        JsonElement completion = JsonSerializer.SerializeToElement(new { duration = 0.002 });
        switch (defect)
        {
            case "not-wave": bytes[0] = 0; break;
            case "broken-riff-length": Array.Clear(bytes, 4, 4); break;
            case "truncated": bytes = bytes[..^2]; break;
            case "wrong-sample-rate": BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(24), 16_000); break;
            case "wrong-channel-count": bytes[22] = 2; break;
            case "wrong-block-alignment": bytes[32] = 4; break;
            case "empty-pcm": BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(40), 0); break;
            case "uneven-pcm": BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(40), 95); bytes[^1] = 0; break;
            case "two-data-chunks":
                bytes = [.. bytes, .. "data"u8, 2, 0, 0, 0, 0, 0];
                BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4), (uint)bytes.Length - 8);
                break;
            case "missing-worker-duration": completion = JsonSerializer.Deserialize<JsonElement>("{}"); break;
            case "wrong-worker-duration": completion = Complete(2); break;
            case "negative-worker-duration": completion = Complete(-1); break;
            case "duplicate-worker-duration": completion = JsonSerializer.Deserialize<JsonElement>("""{"duration":0.002,"duration":0.002}"""); break;
            case "aliased-worker-duration": completion = JsonSerializer.Deserialize<JsonElement>("""{"Duration":0.002,"duration":0.002}"""); break;
        }
        int fallbackCalls = 0;
        await Assert.ThrowsAsync<InvalidDataException>(() => SpeechSynthesisAttempt.ExecuteAsync(_work.FullName,
            async (file, token) => { await File.WriteAllBytesAsync(file, bytes, token); return completion; },
            (_, _) => { fallbackCalls++; return Task.FromResult(Complete(1)); }, default));
        Assert.Equal(0, fallbackCalls);
    }

    [Fact]
    public async Task Oversized_sparse_fallback_is_rejected_without_returning_or_reusing_warm_bytes()
    {
        await Assert.ThrowsAsync<InvalidDataException>(() => SpeechSynthesisAttempt.ExecuteAsync(_work.FullName,
            async (file, token) =>
            {
                await File.WriteAllBytesAsync(file, Wave(24_000), token);
                throw new IOException("Synthetic warm failure.");
            },
            (file, _) =>
            {
                using var output = File.Create(file);
                output.SetLength(32L * 1024 * 1024 + 1);
                return Task.FromResult(Complete(1));
            }, default));
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(1, false)]
    public async Task Odd_ancillary_padding_is_checked_without_editing_verified_pcm(int pad, bool accept)
    {
        byte[] wave = Wave(48, value: 33);
        byte[] bytes = [.. wave[..36], .. "JUNK"u8, 1, 0, 0, 0, 7, (byte)pad, .. wave[36..]];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4), (uint)bytes.Length - 8);
        async Task<JsonElement> Warm(string file, CancellationToken token)
        {
            await File.WriteAllBytesAsync(file, bytes, token);
            return JsonSerializer.SerializeToElement(new { duration = 0.002 });
        }
        if (accept)
        {
            var result = await SpeechSynthesisAttempt.ExecuteAsync(_work.FullName, Warm,
                (_, _) => throw new IOException("No retry expected."), default);
            Assert.Equal(bytes, result.Audio);
        }
        else await Assert.ThrowsAsync<InvalidDataException>(() => SpeechSynthesisAttempt.ExecuteAsync(_work.FullName, Warm,
            (_, _) => throw new IOException("No retry expected."), default));
    }

    [Fact]
    public async Task Invalid_fallback_completion_never_adopts_valid_prior_audio()
    {
        await Assert.ThrowsAsync<InvalidDataException>(() => SpeechSynthesisAttempt.ExecuteAsync(_work.FullName,
            async (file, token) =>
            {
                await File.WriteAllBytesAsync(file, Wave(24_000), token);
                throw new IOException("Synthetic warm failure.");
            },
            async (file, token) =>
            {
                await File.WriteAllBytesAsync(file, Wave(96), token);
                return Complete(1);
            }, default));
    }

    [Fact]
    public async Task Receipt_uses_measured_frames_even_with_a_bounded_rounded_worker_duration()
    {
        byte[] expected = Wave(53, value: 27);
        var result = await SpeechSynthesisAttempt.ExecuteAsync(_work.FullName,
            async (file, token) =>
            {
                await File.WriteAllBytesAsync(file, expected, token);
                return JsonSerializer.SerializeToElement(new { duration = 0.00221 });
            }, (_, _) => throw new IOException("No retry expected."), default);
        Assert.Equal(53d / 24_000, result.DurationSeconds);
        Assert.Equal(expected, result.Audio);
    }

    private static byte[] Wave(int frames, byte value = 0)
    {
        var bytes = new byte[44 + 2 * frames];
        "RIFF"u8.CopyTo(bytes);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4), (uint)bytes.Length - 8);
        "WAVEfmt "u8.CopyTo(bytes.AsSpan(8));
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(16), 16);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(20), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(22), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(24), 24_000);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(28), 48_000);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(32), 2);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(34), 16);
        "data"u8.CopyTo(bytes.AsSpan(36));
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(40), (uint)frames * 2);
        bytes[44] = value;
        return bytes;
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
        Assert.Contains("DurationSeconds = duration", dispatch);
        Assert.Contains("RunSynthesizeOneShotAsync(textArgPath, voice, outputPath, token, generation)", dispatch);
        Assert.Contains("_admission.Check(generation);", dispatch);
    }

    public void Dispose() => _work.Delete(recursive: true);
}
