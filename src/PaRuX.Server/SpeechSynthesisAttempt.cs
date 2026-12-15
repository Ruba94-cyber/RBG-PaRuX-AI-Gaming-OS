using System.Buffers.Binary;
using System.Text.Json;

namespace PaRuX.Server;

/// <summary>Bind the returned audio to the same local attempt as its completion.</summary>
internal static class SpeechSynthesisAttempt
{
    internal const string WarmOutputName = "warm.wav";
    internal const string FallbackOutputName = "fallback.wav";
    internal const int MaximumOutputBytes = 32 * 1024 * 1024;
    private const int SampleRate = 24_000;
    private const int FrameBytes = 2;
    private const int MinimumWaveBytes = 44 + FrameBytes;

    internal static async Task<(JsonElement Result, byte[] Audio, double DurationSeconds)> ExecuteAsync(string workDirectory,
        Func<string, CancellationToken, Task<JsonElement>> warm,
        Func<string, CancellationToken, Task<JsonElement>> oneShot, CancellationToken ct)
    {
        string outputPath = Path.Combine(workDirectory, WarmOutputName);
        ct.ThrowIfCancellationRequested();
        JsonElement result;
        try
        {
            result = await warm(outputPath, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (LocalSpeechAssetsUnavailableException)
        {
            ct.ThrowIfCancellationRequested();
            throw;
        }
        catch
        {
            ct.ThrowIfCancellationRequested();
            // The failed worker may already have written a file, or still be draining.
            // A successful retry must provide its own audio, not consume that file.
            outputPath = Path.Combine(workDirectory, FallbackOutputName);
            result = await oneShot(outputPath, ct).ConfigureAwait(false);
        }

        ct.ThrowIfCancellationRequested();
        if (!File.Exists(outputPath)) throw new InvalidOperationException("The speech engine produced no output file.");
        if ((File.GetAttributes(outputPath) & (FileAttributes.Directory | FileAttributes.Device
            | FileAttributes.ReparsePoint | FileAttributes.Offline | (FileAttributes)0x00440000)) != 0)
            throw InvalidWave();
        await using var input = new FileStream(outputPath, FileMode.Open, FileAccess.Read, FileShare.Read,
            bufferSize: 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        long size = input.Length;
        if (size == 0) throw new InvalidOperationException("The speech engine produced no audio.");
        if (size is < MinimumWaveBytes or > MaximumOutputBytes) throw InvalidWave();
        byte[] bytes = new byte[(int)size];
        await input.ReadExactlyAsync(bytes, ct).ConfigureAwait(false);
        if (await input.ReadAsync(new byte[1], ct).ConfigureAwait(false) != 0 || input.Length != size)
            throw InvalidWave();
        double duration = VerifyPcmWave(bytes, result);
        ct.ThrowIfCancellationRequested();
        return (result, bytes, duration);
    }

    private static double VerifyPcmWave(ReadOnlySpan<byte> wave, JsonElement completion)
    {
        if (!wave[..4].SequenceEqual("RIFF"u8) || !wave.Slice(8, 4).SequenceEqual("WAVE"u8)
            || BinaryPrimitives.ReadUInt32LittleEndian(wave[4..]) != wave.Length - 8)
            throw InvalidWave();

        bool seenFormat = false;
        int frames = 0, chunks = 0;
        for (int offset = 12; offset < wave.Length;)
        {
            if (++chunks > 16 || wave.Length - offset < 8) throw InvalidWave();
            ReadOnlySpan<byte> type = wave.Slice(offset, 4);
            uint length = BinaryPrimitives.ReadUInt32LittleEndian(wave[(offset + 4)..]);
            int body = offset + 8;
            long next = (long)body + length + (length & 1);
            if (next > wave.Length || ((length & 1) != 0 && wave[(int)next - 1] != 0)) throw InvalidWave();
            if (type.SequenceEqual("fmt "u8))
            {
                if (seenFormat || frames != 0 || length != 16) throw InvalidWave();
                var format = wave.Slice(body, 16);
                if (BinaryPrimitives.ReadUInt16LittleEndian(format) != 1
                    || BinaryPrimitives.ReadUInt16LittleEndian(format[2..]) != 1
                    || BinaryPrimitives.ReadUInt32LittleEndian(format[4..]) != SampleRate
                    || BinaryPrimitives.ReadUInt32LittleEndian(format[8..]) != SampleRate * FrameBytes
                    || BinaryPrimitives.ReadUInt16LittleEndian(format[12..]) != FrameBytes
                    || BinaryPrimitives.ReadUInt16LittleEndian(format[14..]) != 16)
                    throw InvalidWave();
                seenFormat = true;
            }
            else if (type.SequenceEqual("data"u8))
            {
                if (!seenFormat || frames != 0 || length == 0 || length % FrameBytes != 0) throw InvalidWave();
                frames = (int)length / FrameBytes;
            }
            else if (!(type.SequenceEqual("JUNK"u8) || type.SequenceEqual("PAD "u8)))
                throw InvalidWave();
            offset = (int)next;
        }

        if (frames == 0 || completion.ValueKind != JsonValueKind.Object) throw InvalidWave();
        double duration = (double)frames / SampleRate;
        double? reported = null;
        foreach (JsonProperty field in completion.EnumerateObject())
        {
            if (!field.Name.Equals("duration", StringComparison.OrdinalIgnoreCase)) continue;
            if (field.Name != "duration" || reported.HasValue || field.Value.ValueKind != JsonValueKind.Number
                || !field.Value.TryGetDouble(out double value) || !double.IsFinite(value) || value <= 0)
                throw InvalidWave();
            reported = value;
        }
        if (!reported.HasValue || Math.Abs(reported.Value - duration) > 0.5 / SampleRate)
            throw InvalidWave();
        return duration;
    }

    private static InvalidDataException InvalidWave() =>
        new("The local speech output did not contain complete 24 kHz mono PCM audio matching its completion.");
}
